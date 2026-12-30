using HSMServer.Core.LogStore;
using HSMServer.ServerConfiguration;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The LogStore settings section (#2036): off by default, an invalid section switches logs off instead of stopping the
    // server, the bundled form derives one write login per class and tenant, and the resave keeps the section as written.
    public class LogStoreConfigTests
    {
        private const string Domain = "hsm.example.com";


        // The environment compose gives the app with HSM_LOGS_MODE=bundled in .env.
        private static string BundledMode(string name) => name == "HSM_LOGS_MODE" ? "bundled" : null;

        private static LogStoreConfig Bind(string json)
        {
            var root = new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
                .Build();

            return LogStoreConfig.Bind(root.GetSection(LogStoreConfig.SectionName));
        }

        // What ServerConfig.ResaveSettings writes for the section.
        private static string Resave(LogStoreConfig config) =>
            JsonSerializer.Serialize(new Dictionary<string, object> { [LogStoreConfig.SectionName] = (object)config.UnboundSection ?? config });

        private const string ExistingJson = """
            {
              "LogStore": {
                "Mode": "Existing",
                "Existing": {
                  "AllowUntrustedCertificate": true,
                  "Classes": [
                    {
                      "Name": "short",
                      "WriteUrl": "https://logs.example.com/vl",
                      "ReadUrl": "https://logs-read.example.com",
                      "NameField": "service",
                      "Retention": "30d",
                      "Write": { "User": "writer", "PasswordSecret": "short-write" },
                      "Read": { "User": "reader", "PasswordSecret": "short-read" },
                      "Tenants": [
                        { "AccountId": 0, "ProjectId": 0, "StreamFields": "service, host" },
                        { "AccountId": 7, "ProjectId": 2, "StreamFields": "app",
                          "Write": { "User": "writer-7", "PasswordSecret": "short-write-7-2" } }
                      ]
                    },
                    {
                      "Name": "long",
                      "WriteUrl": "https://long.example.com",
                      "Tenants": [ { "AccountId": 0, "ProjectId": 0 } ]
                    }
                  ]
                }
              }
            }
            """;


        [Fact]
        public void NoSection_IsOff()
        {
            var config = Bind("{}");

            Assert.Empty(config.Resolve(Domain));
            Assert.Equal(LogStoreMode.Off, config.Options.Mode);
            Assert.False(config.Options.IsOn);
            Assert.Empty(config.Options.Targets);
            Assert.Equal((0u, 0u), config.Options.DefaultTenant);
            Assert.Null(config.Options.DefaultClass);
        }

        [Fact]
        public void Default_Bundled_Values_MatchTheCompose()
        {
            var config = new LogStoreConfig();

            Assert.Equal(LogStoreMode.Off, config.Mode);
            Assert.Equal("short,long", config.Bundled.Classes);
            Assert.Equal("0:0", config.Bundled.Tenants);
            Assert.Equal(string.Empty, config.Bundled.PublicUrl);
        }

        [Fact]
        public void Existing_BuildsOneTargetPerClassAndTenant()
        {
            var config = Bind(ExistingJson);

            Assert.Empty(config.Resolve(Domain));

            var options = config.Options;
            Assert.Equal(LogStoreMode.Existing, options.Mode);
            Assert.True(options.AllowUntrustedCertificate);
            Assert.Equal(["short", "long"], options.Classes);
            Assert.Equal("short", options.DefaultClass);
            Assert.Equal([(0u, 0u), (7u, 2u)], options.Tenants);
            Assert.Equal(3, options.Targets.Count);

            var short00 = options.Find("short", 0, 0);
            Assert.Equal(new Uri("https://logs.example.com/vl"), short00.WriteUri);
            Assert.Equal(new Uri("https://logs-read.example.com"), short00.ReadUri);
            Assert.Equal(new LogStoreLogin("writer", "short-write"), short00.Write);
            Assert.Equal(new LogStoreLogin("reader", "short-read"), short00.Read);
            Assert.Equal(["service", "host"], short00.StreamFields);
            Assert.Equal("service", short00.NameField);
            Assert.Equal(TimeSpan.FromDays(30), short00.Retention);
            Assert.False(short00.IsBundled);
            Assert.Equal("0:0", short00.Tenant);

            // A tenant's own write login replaces the class's; the read login stays the class's.
            var short72 = options.Find("short", 7, 2);
            Assert.Equal(new LogStoreLogin("writer-7", "short-write-7-2"), short72.Write);
            Assert.Equal(new LogStoreLogin("reader", "short-read"), short72.Read);
            Assert.Equal(["app"], short72.StreamFields);

            // Without ReadUrl the class is read where it is written; without logins it needs none; without a
            // retention it is unknown.
            var long00 = options.Find("long", 0, 0);
            Assert.Equal(long00.WriteUri, long00.ReadUri);
            Assert.Null(long00.Write);
            Assert.Null(long00.Read);
            Assert.Empty(long00.StreamFields);
            Assert.Equal(LogStoreOptions.BundledNameField, long00.NameField);
            Assert.Null(long00.Retention);
            Assert.Null(options.RetentionOf("long"));
            Assert.Null(options.RetentionOf("nope"));

            Assert.Equal(2, options.TargetsOf(0, 0).Count);
            Assert.Single(options.TargetsOf(7, 2));
            Assert.Empty(options.TargetsOf(1, 1));
        }

        // HSM deletes nothing from a store (#2034) and has no use for these logins; a configuration that names them is valid
        // as before, and the resave of every start keeps what the operator wrote.
        [Fact]
        public void Existing_DeleteLogin_PerClassAndTenant_IsStillRead_AndKeptByTheResave()
        {
            var config = Bind("""
                {
                  "LogStore": {
                    "Mode": "Existing",
                    "Existing": {
                      "Classes": [
                        {
                          "Name": "short",
                          "WriteUrl": "https://logs.example.com",
                          "Delete": { "User": "deleter", "PasswordSecret": "short-delete" },
                          "Tenants": [
                            { "AccountId": 0, "ProjectId": 0 },
                            { "AccountId": 7, "ProjectId": 2,
                              "Delete": { "User": "deleter-7", "PasswordSecret": "short-delete-7-2" } }
                          ]
                        },
                        { "Name": "long", "WriteUrl": "https://long.example.com", "Tenants": [ { "AccountId": 0, "ProjectId": 0 } ] }
                      ]
                    }
                  }
                }
                """);

            Assert.Empty(config.Resolve(Domain));

            Assert.True(config.Options.IsOn);
            Assert.Equal(3, config.Options.Targets.Count);

            var once = Resave(config);
            var again = Bind(once);

            Assert.Empty(again.Resolve(Domain));
            Assert.Equal(once, Resave(again));
            Assert.Contains("\"Delete\":{\"User\":\"deleter\",\"PasswordSecret\":\"short-delete\"}", once);
            Assert.Contains("\"Delete\":{\"User\":\"deleter-7\",\"PasswordSecret\":\"short-delete-7-2\"}", once);
        }

        [Fact]
        public void Existing_DeleteLogin_BadSecretName_SwitchesLogsOff()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Existing", "Existing": { "Classes": [ { "Name": "short", "WriteUrl": "https://a", "Delete": { "User": "d", "PasswordSecret": "../x" }, "Tenants": [ { } ] } ] } } }""");

            Assert.Contains(config.Resolve(Domain), e => e.Contains("is not a secret file name"));
            Assert.False(config.Options.IsOn);
        }

        [Theory]
        [InlineData("\"Classes\": []", "Classes is empty")]
        [InlineData("\"Classes\": [ { \"Name\": \"Short\", \"WriteUrl\": \"https://a\", \"Tenants\": [ { } ] } ]", "is not a class name")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"ftp://a\", \"Tenants\": [ { } ] } ]", "WriteUrl must be an absolute http(s) address")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a?x=1\", \"Tenants\": [ { } ] } ]", "WriteUrl must be an absolute http(s) address")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://u:p@a\", \"Tenants\": [ { } ] } ]", "WriteUrl must be an absolute http(s) address")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\" } ]", "Tenants is empty")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"Tenants\": [ { }, { } ] } ]", "is listed twice")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"Tenants\": [ { } ] }, { \"Name\": \"short\", \"WriteUrl\": \"https://b\", \"Tenants\": [ { } ] } ]", "is listed twice")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"NameField\": \"a=b\", \"Tenants\": [ { } ] } ]", "is not a field name")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"Tenants\": [ { \"StreamFields\": \"a,a\" } ] } ]", "names a field twice")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"Tenants\": [ { \"StreamFields\": \"a}\" } ] } ]", "is not a field name")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"Write\": { \"User\": \"a:b\", \"PasswordSecret\": \"s\" }, \"Tenants\": [ { } ] } ]", "contains ':'")]
        [InlineData("\"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"Read\": { \"User\": \"r\", \"PasswordSecret\": \"../etc/passwd\" }, \"Tenants\": [ { } ] } ]", "is not a secret file name")]
        public void Existing_Invalid_SwitchesLogsOff(string classes, string expected)
        {
            var config = Bind($"{{ \"LogStore\": {{ \"Mode\": \"Existing\", \"Existing\": {{ {classes} }} }} }}");

            var errors = config.Resolve(Domain);

            Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
            Assert.Equal(errors, config.Errors);
            Assert.False(config.Options.IsOn);
        }

        // An address with a login is refused without being quoted: the error is logged.
        [Fact]
        public void Existing_AnAddressWithALogin_IsRefused_WithoutQuotingIt()
        {
            var config = Bind("{ \"LogStore\": { \"Mode\": \"Existing\", \"Existing\": { \"Classes\": [ { \"Name\": \"short\", \"WriteUrl\": \"https://u:s3cret@a\", \"Tenants\": [ { } ] } ] } } }");

            var errors = config.Resolve(Domain);

            Assert.Contains(errors, e => e.Contains("user part, not shown", StringComparison.Ordinal));
            Assert.DoesNotContain(errors, e => e.Contains("s3cret", StringComparison.Ordinal));
        }

        [Fact]
        public void Existing_UnreadableRetention_IsUnknown_AndOnlyWarned()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://a", "Retention": "two months", "Tenants": [ { } ] } ] } } }
                """);

            Assert.Empty(config.Resolve(Domain));
            Assert.True(config.Options.IsOn);
            Assert.Null(config.Options.RetentionOf("short"));
            Assert.Contains("two months", Assert.Single(config.Warnings));
        }

        [Fact]
        public void Existing_StreamFieldsNamingApplicationAndLog_BecomeModuleAndKind_InTheResave_AndAreWarned()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://a", "Tenants": [
                    { "AccountId": 0, "ProjectId": 0, "StreamFields": "product, host, application, log" },
                    { "AccountId": 7, "ProjectId": 0, "StreamFields": "service,log" } ] } ] } } }
                """);

            Assert.Empty(config.Resolve(Domain));
            Assert.Equal(["product", "host", "module", "kind"], config.Options.Find("short", 0, 0).StreamFields);
            // A list that does not name both old fields is the operator's own and stays.
            Assert.Equal(["service", "log"], config.Options.Find("short", 7, 0).StreamFields);

            var warning = Assert.Single(config.Warnings);
            Assert.Contains("'product,host,module,kind'", warning, StringComparison.Ordinal);

            var resaved = Resave(config);
            Assert.Contains("\"StreamFields\":\"product,host,module,kind\"", resaved, StringComparison.Ordinal);
            Assert.Contains("\"StreamFields\":\"service,log\"", resaved, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("product,host,module,kind,application,log")]
        [InlineData("application")]
        [InlineData("")]
        public void RenamedStampedFields_LeavesAListThatIsNotTheOldOne(string fields) =>
            Assert.Null(LogStoreConfig.RenamedStampedFields(fields));

        [Fact]
        public void Bundled_OneWriteLoginPerClassAndTenant_ThroughHsmCaddy()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled", "Bundled": { "Tenants": "0:0, 7:3" } } }""");

            Assert.Empty(config.Resolve(Domain, BundledMode));

            var options = config.Options;
            Assert.Equal(LogStoreMode.Bundled, options.Mode);
            Assert.False(options.AllowUntrustedCertificate);
            Assert.Equal(["short", "long"], options.Classes);
            Assert.Equal((0u, 0u), options.DefaultTenant);
            Assert.Equal(4, options.Targets.Count);

            var long73 = options.Find("long", 7, 3);
            Assert.Equal(new Uri("https://hsm.example.com/logs/long"), long73.WriteUri);
            Assert.Equal(new LogStoreLogin("tenant-7-3", "logs-long-7-3"), long73.Write);
            Assert.Equal(new Uri("http://logs-long:9428/logs/long"), long73.ReadUri);
            Assert.Null(long73.Read);
            Assert.True(long73.IsBundled);
            Assert.Equal(LogStoreOptions.BundledStreamFields, long73.StreamFields);
            Assert.Equal(LogStoreOptions.BundledNameField, long73.NameField);

            // Every class and tenant has its own login: a host given one can write into that tenant only.
            Assert.Equal(4, options.Targets.Select(t => t.Write).Distinct().Count());
            Assert.Equal(4, options.Targets.Select(t => t.Write.PasswordSecret).Distinct().Count());
            Assert.All(options.Targets, t => Assert.True(LogStoreSecretFolder.IsValidName(t.Write.PasswordSecret)));
        }

        [Fact]
        public void BundledWriteLogin_IsTheConventionCaddyReads()
        {
            // caddy/docker-entrypoint.sh: the file logs-<class>-<account>-<project> holds the password of the user
            // tenant-<account>-<project>, which writes into that tenant.
            Assert.Equal(new LogStoreLogin("tenant-0-0", "logs-short-0-0"), LogStoreConfig.BundledWriteLogin("short", 0, 0));
            Assert.Equal(new LogStoreLogin("tenant-4294967295-12", "logs-long-4294967295-12"), LogStoreConfig.BundledWriteLogin("long", uint.MaxValue, 12));
        }

        [Fact]
        public void Bundled_Retention_ComesFromTheComposeVariables()
        {
            var environment = new Dictionary<string, string>
            {
                ["HSM_LOGS_SHORT_RETENTION"] = "2w",
                ["HSM_LOGS_LONG_RETENTION"] = "1y",
                ["HSM_LOGS_MODE"] = "bundled",
            };
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            Assert.Empty(config.Resolve(Domain, environment.GetValueOrDefault));

            Assert.Equal(TimeSpan.FromDays(14), config.Options.RetentionOf("short"));
            Assert.Equal(TimeSpan.FromDays(365), config.Options.RetentionOf("long"));
            Assert.Equal("HSM_LOGS_MY_CLASS_RETENTION", LogStoreConfig.RetentionVariable("my-class"));
        }

        [Fact]
        public void Bundled_Retention_DefaultsToTheComposeDefaults()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short,long" } } }""");

            Assert.Empty(config.Resolve(Domain, BundledMode));

            Assert.Equal(TimeSpan.FromDays(60), config.Options.RetentionOf("short"));
            Assert.Equal(TimeSpan.FromDays(365), config.Options.RetentionOf("long"));
            Assert.Empty(config.Warnings);
        }

        // The disk cap is shown on the admin page (#2043): compose passes HSM_LOGS_<CLASS>_MAX_DISK to the app with the
        // value its store runs with.
        [Fact]
        public void Bundled_MaxDisk_ComesFromTheComposeVariables_WithTheComposeDefault()
        {
            var environment = new Dictionary<string, string>
            {
                ["HSM_LOGS_SHORT_MAX_DISK"] = " 20GiB ",
                ["HSM_LOGS_MODE"] = "bundled",
            };
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            Assert.Empty(config.Resolve(Domain, environment.GetValueOrDefault));

            Assert.All(config.Options.Targets.Where(t => t.ClassName == "short"), t => Assert.Equal("20GiB", t.MaxDisk));
            Assert.All(config.Options.Targets.Where(t => t.ClassName == "long"), t => Assert.Equal("50GiB", t.MaxDisk));
            Assert.Empty(config.Warnings);
            Assert.Equal("HSM_LOGS_MY_CLASS_MAX_DISK", LogStoreConfig.MaxDiskVariable("my-class"));
        }

        [Theory]
        [InlineData("lots")]
        [InlineData("50 GiB; rm -rf /")]
        [InlineData("-1GiB")]
        public void Bundled_MaxDiskThatIsNoSize_IsUnknownAndWarned_AndLogsStayOn(string value)
        {
            var environment = new Dictionary<string, string>
            {
                ["HSM_LOGS_LONG_MAX_DISK"] = value,
                ["HSM_LOGS_MODE"] = "bundled",
            };
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            Assert.Empty(config.Resolve(Domain, environment.GetValueOrDefault));

            Assert.True(config.Options.IsOn);
            Assert.All(config.Options.Targets.Where(t => t.ClassName == "long"), t => Assert.Null(t.MaxDisk));
            Assert.Contains(config.Warnings, w => w.Contains("HSM_LOGS_LONG_MAX_DISK", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("50GiB")]
        [InlineData("500MB")]
        [InlineData("1.5TiB")]
        [InlineData("1073741824")]
        public void Bundled_MaxDisk_TakesTheSizesTheStoreTakes(string value)
        {
            var environment = new Dictionary<string, string> { ["HSM_LOGS_SHORT_MAX_DISK"] = value, ["HSM_LOGS_MODE"] = "bundled" };
            var config = Bind("""{ "LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short" } } }""");

            Assert.Empty(config.Resolve(Domain, environment.GetValueOrDefault));

            Assert.Equal(value, config.Options.Find("short", 0, 0).MaxDisk);
            Assert.Empty(config.Warnings);
        }

        [Fact]
        public void Existing_MaxDisk_IsUnknown()
        {
            var config = Bind(ExistingJson);

            Assert.Empty(config.Resolve(Domain, name => name == "HSM_LOGS_SHORT_MAX_DISK" ? "20GiB" : null));

            Assert.All(config.Options.Targets, t => Assert.Null(t.MaxDisk));
        }

        [Fact]
        public void Bundled_PublicUrl_ReplacesTheDomain()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short", "PublicUrl": "https://logs.example.org:8443/hsm/" } } }""");

            Assert.Empty(config.Resolve(null, BundledMode));

            Assert.Equal(new Uri("https://logs.example.org:8443/hsm/logs/short"), config.Options.Find("short", 0, 0).WriteUri);
        }

        [Theory]
        [InlineData("""{ "Classes": "" }""", "Classes is empty")]
        [InlineData("""{ "Classes": "short,Short" }""", "'Short' is not a class of docker-compose.yml")]
        [InlineData("""{ "Classes": "short,short" }""", "names a class twice")]
        // docker-compose.yml runs a store, and Caddy's entrypoint a write route, for short and long only.
        [InlineData("""{ "Classes": "short,audit" }""", "'audit' is not a class of docker-compose.yml (short, long)")]
        [InlineData("""{ "Classes": "long-term" }""", "'long-term' is not a class of docker-compose.yml (short, long)")]
        [InlineData("""{ "Tenants": "" }""", "Tenants is empty")]
        [InlineData("""{ "Tenants": "0" }""", "is not a tenant")]
        [InlineData("""{ "Tenants": "-1:0" }""", "is not a tenant")]
        [InlineData("""{ "Tenants": "+1:0" }""", "is not a tenant")]
        [InlineData("""{ "Tenants": "4294967296:0" }""", "is not a tenant")]
        [InlineData("""{ "Tenants": "0:0,0:0" }""", "names the tenant 0:0 twice")]
        [InlineData("""{ "PublicUrl": "hsm.example.com" }""", "PublicUrl must be an absolute http(s) address")]
        public void Bundled_Invalid_SwitchesLogsOff(string bundled, string expected)
        {
            var config = Bind($$"""{ "LogStore": { "Mode": "Bundled", "Bundled": {{bundled}} } }""");

            var errors = config.Resolve(Domain, BundledMode);

            Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
            Assert.False(config.Options.IsOn);
        }

        [Fact]
        public void Bundled_WithoutAnAddress_SwitchesLogsOff()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            var error = Assert.Single(config.Resolve(" ", BundledMode));

            Assert.Contains(LogStoreConfig.DomainVariable, error);
            Assert.False(config.Options.IsOn);
        }

        // The bundled store is switched in .env (HSM_LOGS_MODE=bundled), which Caddy reads too: the settings alone do not
        // switch HSM to it, so HSM and Caddy cannot disagree about whether the write routes exist.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("off")]
        [InlineData("Bundled ")]
        public void Bundled_WithoutTheComposeMode_SwitchesLogsOff(string mode)
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            var error = Assert.Single(config.Resolve(Domain, name => name == LogStoreConfig.ModeVariable ? mode : null));

            Assert.Contains("HSM_LOGS_MODE=bundled", error);
            Assert.False(config.Options.IsOn);
        }

        [Fact]
        public void ComposeModeBundled_WithTheSectionOff_IsWarned()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Off" } }""");

            Assert.Empty(config.Resolve(Domain, BundledMode));

            Assert.False(config.Options.IsOn);
            Assert.Contains("HSM_LOGS_MODE", Assert.Single(config.Warnings));
        }

        [Fact]
        public void UnbindableSection_SwitchesLogsOff_AndIsWrittenBackAsItWas()
        {
            var config = Bind("""{ "LogStore": { "Mode": "bundeld", "Bundled": { "Tenants": "0:0" } } }""");

            var error = Assert.Single(config.Resolve(Domain));

            Assert.Contains("could not be read", error);
            Assert.False(config.Options.IsOn);

            using var resaved = JsonDocument.Parse(Resave(config));
            var section = resaved.RootElement.GetProperty(LogStoreConfig.SectionName);
            Assert.Equal("bundeld", section.GetProperty("Mode").GetString());
            Assert.Equal("0:0", section.GetProperty("Bundled").GetProperty("Tenants").GetString());
        }

        [Fact]
        public void UnbindableList_IsWrittenBackAsAnArray()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://a", "Tenants": [ { "AccountId": "x" } ] } ] } } }
                """);

            // The binder skips the entry without a word; the section must not lose it.
            Assert.Contains("could not be read", Assert.Single(config.Resolve(Domain)));
            Assert.False(config.Options.IsOn);

            using var resaved = JsonDocument.Parse(Resave(config));
            var tenants = resaved.RootElement.GetProperty(LogStoreConfig.SectionName).GetProperty("Existing").GetProperty("Classes")[0].GetProperty("Tenants");
            Assert.Equal(JsonValueKind.Array, tenants.ValueKind);
            Assert.Equal("x", tenants[0].GetProperty("AccountId").GetString());
        }

        [Fact]
        public void UnconvertibleEntry_AmongValidOnes_IsNotDropped()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://a", "Tenants": [ { "AccountId": 1 }, { "AccountId": "-2" } ] } ] } } }
                """);

            Assert.Contains("Tenants", Assert.Single(config.Resolve(Domain)));
            Assert.False(config.Options.IsOn);
            Assert.Contains("\"-2\"", Resave(config));
        }

        [Fact]
        public void Resave_IsStable_AndHoldsNoPassword()
        {
            var first = Bind(ExistingJson);
            first.Resolve(Domain);

            var once = Resave(first);
            var second = Bind(once);
            second.Resolve(Domain);
            var twice = Resave(second);

            Assert.Equal(once, twice);
            Assert.Equal(first.Options.ToString(), second.Options.ToString());
            Assert.Equal(3, second.Options.Targets.Count);
            Assert.DoesNotContain("Options", once);
            Assert.DoesNotContain("Errors", once);
            Assert.Contains("\"Mode\":\"Existing\"", once);
        }

        [Fact]
        public void Resave_OfTheDefaults_IsOff()
        {
            var config = Bind("{}");
            config.Resolve(Domain);

            var again = Bind(Resave(config));

            Assert.Empty(again.Resolve(Domain));
            Assert.False(again.Options.IsOn);
        }


        // === The addresses readers query (#2042) ===

        [Fact]
        public void Existing_QueryUrlAndUiUrl_AreTheClassesOwn_AndQueryFallsBackToTheReadUrl_NeverTheWriteUrl()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://w.example.com", "ReadUrl": "http://vl-internal:9428",
                    "QueryUrl": "https://logs.example.com/vl", "UiUrl": "https://logs.example.com/vl/select/vmui", "Tenants": [ { } ] },
                  { "Name": "mid", "WriteUrl": "https://w2.example.com", "ReadUrl": "https://r2.example.com", "Tenants": [ { } ] },
                  { "Name": "long", "WriteUrl": "https://w3.example.com", "Tenants": [ { } ] } ] } } }
                """);

            Assert.Empty(config.Resolve(Domain));

            var shortClass = config.Options.Find("short", 0, 0);
            Assert.Equal(new Uri("http://vl-internal:9428"), shortClass.ReadUri);
            Assert.Equal(new Uri("https://logs.example.com/vl"), shortClass.QueryUri);
            Assert.Equal(new Uri("https://logs.example.com/vl/select/vmui"), shortClass.UiUri);

            Assert.Equal(new Uri("https://r2.example.com"), config.Options.Find("mid", 0, 0).QueryUri);
            Assert.Null(config.Options.Find("mid", 0, 0).UiUri);

            // Only WriteUrl: HSM reads there, but it is never published.
            Assert.Equal(new Uri("https://w3.example.com"), config.Options.Find("long", 0, 0).ReadUri);
            Assert.Null(config.Options.Find("long", 0, 0).QueryUri);
        }

        /// <summary>
        /// From the settings to the address given to readers outside HSM (#2042): QueryUrl wins, else ReadUrl; a class with only
        /// WriteUrl has no such address: its ingest address is never given to a reader.
        /// </summary>
        [Fact]
        public void TheReadersAddress_IsQueryUrlElseReadUrl_NeverTheWriteUrl()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://w1.example.com", "ReadUrl": "https://r1.example.com", "QueryUrl": "https://q1.example.com", "Tenants": [ { } ] },
                  { "Name": "mid", "WriteUrl": "https://w2.example.com", "ReadUrl": "https://r2.example.com", "Tenants": [ { } ] },
                  { "Name": "long", "WriteUrl": "https://w3.example.com", "Tenants": [ { } ] } ] } } }
                """);

            Assert.Empty(config.Resolve(Domain));
            var addresses = new StoreQueryAddresses(config.Options);

            Assert.Equal("https://q1.example.com", addresses.Of(config.Options.Find("short", 0, 0)).Url);
            Assert.Equal("https://r2.example.com", addresses.Of(config.Options.Find("mid", 0, 0)).Url);

            var writeOnly = addresses.Of(config.Options.Find("long", 0, 0));
            Assert.Equal(("store", null, StoreQueryAddresses.NoReadAddressUnavailable), (writeOnly.Via, writeOnly.Url, writeOnly.Unavailable));
        }

        [Theory]
        [InlineData("QueryUrl", "ftp://a")]
        [InlineData("QueryUrl", "https://a?x=1")]
        [InlineData("QueryUrl", "relative/path")]
        [InlineData("UiUrl", "ftp://a")]
        [InlineData("UiUrl", "https://a#vmui")]
        public void Existing_QueryUrlAndUiUrl_AreCheckedLikeReadUrl(string key, string value)
        {
            var config = Bind($"{{ \"LogStore\": {{ \"Mode\": \"Existing\", \"Existing\": {{ \"Classes\": [ {{ \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"{key}\": \"{value}\", \"Tenants\": [ {{ }} ] }} ] }} }} }}");

            var errors = config.Resolve(Domain);

            Assert.Contains(errors, e => e.Contains($"{key} must be an absolute http(s) address", StringComparison.Ordinal));
            Assert.False(config.Options.IsOn);
        }

        [Theory]
        [InlineData("QueryUrl")]
        [InlineData("UiUrl")]
        public void Existing_AQueryOrUiAddressWithALogin_IsRefused_WithoutQuotingIt(string key)
        {
            var config = Bind($"{{ \"LogStore\": {{ \"Mode\": \"Existing\", \"Existing\": {{ \"Classes\": [ {{ \"Name\": \"short\", \"WriteUrl\": \"https://a\", \"{key}\": \"https://u:s3cret@b\", \"Tenants\": [ {{ }} ] }} ] }} }} }}");

            var errors = config.Resolve(Domain);

            Assert.Contains(errors, e => e.Contains("user part, not shown", StringComparison.Ordinal));
            Assert.DoesNotContain(errors, e => e.Contains("s3cret", StringComparison.Ordinal));
        }

        [Fact]
        public void Resave_KeepsQueryUrlAndUiUrl()
        {
            var first = Bind("""
                { "LogStore": { "Mode": "Existing", "Existing": { "Classes": [
                  { "Name": "short", "WriteUrl": "https://w.example.com", "QueryUrl": "https://q.example.com", "UiUrl": "https://ui.example.com",
                    "Tenants": [ { } ] } ] } } }
                """);
            first.Resolve(Domain);

            var once = Resave(first);
            var second = Bind(once);

            Assert.Empty(second.Resolve(Domain));
            Assert.Equal(once, Resave(second));
            Assert.Contains("\"QueryUrl\":\"https://q.example.com\"", once);
            Assert.Contains("\"UiUrl\":\"https://ui.example.com\"", once);
            Assert.Equal(new Uri("https://q.example.com"), second.Options.Find("short", 0, 0).QueryUri);
            Assert.Equal(new Uri("https://ui.example.com"), second.Options.Find("short", 0, 0).UiUri);
        }

        [Fact]
        public void Bundled_HasNoQueryOrUiAddress()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            Assert.Empty(config.Resolve(Domain, BundledMode));
            Assert.All(config.Options.Targets, t => Assert.Null(t.QueryUri));
            Assert.All(config.Options.Targets, t => Assert.Null(t.UiUri));
        }

        [Fact]
        public void Sensors_DefaultToThePlan_AndAreWrittenBack()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled" } }""");

            Assert.Empty(config.Resolve(Domain, BundledMode));
            Assert.Equal(HSMServer.Core.LogSensors.LogSensorOptions.Default, config.SensorOptions);
            Assert.Contains("\"Sensors\":{\"StreamPeriodMinutes\":5,", Resave(config));
        }

        [Fact]
        public void Sensors_AreRead_FromTheSection()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Bundled", "Sensors": { "StreamPeriodMinutes": 10, "QueryTimeoutSeconds": 20,
                  "MaxStreamsPerProduct": 50 } } }
                """);

            Assert.Empty(config.Resolve(Domain, BundledMode));
            Assert.Empty(config.Warnings);
            Assert.Equal(TimeSpan.FromMinutes(10), config.SensorOptions.StreamPeriod);
            Assert.Equal(TimeSpan.FromSeconds(20), config.SensorOptions.QueryTimeout);
            Assert.Equal(50, config.SensorOptions.MaxStreamsPerProduct);
        }

        // Earlier builds wrote the two settings of the credentials check into every file. One of them out of its range used to
        // put all the settings of the section back to their defaults; now nothing reads them.
        [Fact]
        public void Sensors_WithTheSettingsOfTheRemovedCredentialsCheck_AreReadWithoutThem_AndWrittenBackWithoutThem()
        {
            var config = Bind("""
                { "LogStore": { "Mode": "Bundled", "Sensors": { "StreamPeriodMinutes": 10, "CredentialsPeriodMinutes": 0, "CredentialsWindowMinutes": 60,
                  "MaxStreamsPerProduct": 50 } } }
                """);

            Assert.Empty(config.Resolve(Domain, BundledMode));
            Assert.Empty(config.Warnings);
            Assert.Equal(HSMServer.Core.LogSensors.LogSensorOptions.Default with { StreamPeriod = TimeSpan.FromMinutes(10), MaxStreamsPerProduct = 50 },
                config.SensorOptions);
            Assert.DoesNotContain("Credentials", Resave(config));
        }

        [Fact]
        public void Sensors_WithProblems_RunWithTheDefaults_AndAreWarned_WithoutSwitchingLogsOff()
        {
            var config = Bind("""{ "LogStore": { "Mode": "Bundled", "Sensors": { "StreamPeriodMinutes": 0, "MaxConcurrentQueries": 99 } } }""");

            Assert.Empty(config.Resolve(Domain, BundledMode));
            Assert.True(config.Options.IsOn);
            Assert.Equal(HSMServer.Core.LogSensors.LogSensorOptions.Default, config.SensorOptions);

            var warning = Assert.Single(config.Warnings);
            Assert.Contains("Sensors.StreamPeriodMinutes = 0", warning);
            Assert.Contains("Sensors.MaxConcurrentQueries = 99", warning);
        }
    }
}
