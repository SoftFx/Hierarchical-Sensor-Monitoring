using HSMServer.ServerConfiguration;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.Authentication.Sso
{
    // #1873: ServerConfig rewrites the settings file on every start. An Oidc value the
    // binder rejected must survive that rewrite as the operator wrote it; replaced by the
    // default, the next start would find a valid section and turn SSO on with settings the
    // operator never chose (e.g. AutoCreateUsers true, a 12 h session).
    public sealed class OidcSettingsResaveTests : IDisposable
    {
        private const string Secret = "s3cr3t-value-for-tests";

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "hsm-oidc-resave-" + Guid.NewGuid().ToString("N"));

        private string SettingsFile => Path.Combine(_directory, "appsettings.json");


        public OidcSettingsResaveTests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, true);
            }
            catch (IOException) { }
        }


        [Fact]
        public void RejectedValues_KeepSsoOff_AcrossRestarts_AndStayInTheFile()
        {
            File.WriteAllText(SettingsFile, """
                {
                  "Oidc": {
                    "Enabled": true,
                    "Authority": "https://sso.example.test/application/o/hsm/",
                    "ClientId": "hsm",
                    "AutoCreateUsers": "no",
                    "SessionLifetime": "1h"
                  }
                }
                """);

            for (var start = 1; start <= 3; start++)
            {
                var server = Start();

                Assert.False(server.Oidc.IsActive, $"start {start}: SSO must stay off");
                Assert.Contains(server.OidcErrors, error => error.Contains("Oidc.AutoCreateUsers = 'no'"));
                Assert.Contains(server.OidcErrors, error => error.Contains("Oidc.SessionLifetime = '1h'"));

                var oidc = ReadFile()["Oidc"];
                Assert.Equal("no", (string)oidc["AutoCreateUsers"]);
                Assert.Equal("1h", (string)oidc["SessionLifetime"]);
                // The accepted values are still written back.
                Assert.Equal("hsm", (string)oidc["ClientId"]);
                Assert.True((bool)oidc["Enabled"]);
            }

            Assert.DoesNotContain(Secret, File.ReadAllText(SettingsFile));
        }

        [Fact]
        public void RejectedEnabled_StaysAsWritten()
        {
            File.WriteAllText(SettingsFile, """{ "Oidc": { "Enabled": "yes", "Authority": "https://sso.example.test/", "ClientId": "hsm" } }""");

            for (var start = 1; start <= 2; start++)
            {
                var server = Start();

                Assert.False(server.Oidc.IsActive);
                Assert.Contains(server.OidcErrors, error => error.Contains("Oidc.Enabled = 'yes'"));
                Assert.Equal("yes", (string)ReadFile()["Oidc"]["Enabled"]);
            }
        }

        [Fact]
        public void RejectedList_StaysAsWritten()
        {
            File.WriteAllText(SettingsFile, """
                { "Oidc": { "Enabled": true, "Authority": "https://sso.example.test/", "ClientId": "hsm",
                            "Scopes": ["openid", "profile", "groups"] } }
                """);

            for (var start = 1; start <= 2; start++)
            {
                var server = Start();

                Assert.False(server.Oidc.IsActive);
                Assert.Contains(server.OidcErrors, error => error.Contains("Oidc.Scopes must be a single value"));

                var scopes = ReadFile()["Oidc"]["Scopes"].AsArray();
                Assert.Equal(["openid", "profile", "groups"], scopes.GetValues<string>());
            }
        }

        // The JSON provider gives a JSON null as "" (rejected by the bool and TimeSpan
        // converters) and an empty list or object as a key with no value and no children,
        // which a plain section[key] read cannot tell from an absent key.
        [Theory]
        [InlineData("AutoCreateUsers", "null")]
        [InlineData("AutoCreateUsers", "[]")]
        [InlineData("AutoCreateUsers", "{}")]
        [InlineData("SessionLifetime", "null")]
        [InlineData("SessionLifetime", "[]")]
        [InlineData("SessionLifetime", "{}")]
        public void NullOrEmptyListOrObject_KeepsSsoOff_AndStaysAsWritten(string key, string raw)
        {
            File.WriteAllText(SettingsFile, $$"""
                { "Oidc": { "Enabled": true, "Authority": "https://sso.example.test/", "ClientId": "hsm", "{{key}}": {{raw}} } }
                """);

            for (var start = 1; start <= 2; start++)
            {
                var server = Start();

                Assert.False(server.Oidc.IsActive, $"start {start}: SSO must stay off");
                Assert.Contains(server.OidcErrors, error => error.Contains($"Oidc.{key}"));

                var oidc = ReadFile()["Oidc"].AsObject();
                Assert.True(oidc.ContainsKey(key));
                Assert.Equal(raw, oidc[key]?.ToJsonString() ?? "null");
            }
        }

        // The provider merges repeated sections ("Oidc" and "oidc", or "Oidc" twice) key by
        // key and refuses the same key in two of them; the rejected value may sit in any one.
        [Theory]
        [InlineData("Oidc", "oidc", true)]
        [InlineData("Oidc", "oidc", false)]
        [InlineData("Oidc", "Oidc", true)]
        [InlineData("Oidc", "Oidc", false)]
        public void RejectedValue_InARepeatedSection_StaysAsWritten(string first, string second, bool rejectedInFirst)
        {
            var rejected = "\"AutoCreateUsers\": \"no\"";
            var other = "\"DisplayName\": \"Authentik\"";

            File.WriteAllText(SettingsFile, $$"""
                { "{{first}}": { "Enabled": true, "Authority": "https://sso.example.test/", "ClientId": "hsm", {{(rejectedInFirst ? rejected : other)}} },
                  "{{second}}": { {{(rejectedInFirst ? other : rejected)}} } }
                """);

            for (var start = 1; start <= 2; start++)
            {
                var server = Start();

                Assert.False(server.Oidc.IsActive, $"start {start}: SSO must stay off");
                Assert.Equal("Authentik", server.Oidc.DisplayName);
                Assert.Equal("no", (string)ReadFile()["Oidc"]["AutoCreateUsers"]);
            }
        }

        [Fact]
        public void RejectedValue_KeyIsMatchedCaseInsensitively_AndCommentsAreAccepted()
        {
            File.WriteAllText(SettingsFile, """
                {
                  // operator note
                  "oidc": { "enabled": true, "authority": "https://sso.example.test/", "clientId": "hsm", "sessionLifetime": "1h", },
                }
                """);

            for (var start = 1; start <= 2; start++)
            {
                var server = Start();

                Assert.False(server.Oidc.IsActive);
                Assert.Equal("1h", (string)ReadFile()["Oidc"]["sessionLifetime"]);
                Assert.Null(ReadFile()["Oidc"]["SessionLifetime"]);
            }
        }

        [Fact]
        public void RejectedValueFromTheEnvironment_IsNotWrittenToTheFile()
        {
            // The file is registered after the environment and would override it: a default
            // written here would hide the operator's (rejected) environment value next start.
            File.WriteAllText(SettingsFile, """{ "Oidc": { "Enabled": true, "Authority": "https://sso.example.test/", "ClientId": "hsm" } }""");

            for (var start = 1; start <= 2; start++)
            {
                var server = Start(("Oidc:SessionLifetime", "1h"));

                Assert.False(server.Oidc.IsActive);
                Assert.Contains(server.OidcErrors, error => error.Contains("Oidc.SessionLifetime = '1h'"));
                Assert.Null(ReadFile()["Oidc"]["SessionLifetime"]);
            }
        }

        [Fact]
        public void ValidSection_IsResaved_AndTheResaveIsIdempotent()
        {
            File.WriteAllText(SettingsFile, """
                { "Oidc": { "Enabled": true, "Authority": "https://sso.example.test/", "ClientId": "hsm",
                            "AutoCreateUsers": false, "SessionLifetime": "01:00:00" } }
                """);

            var first = Start();
            var afterFirst = ReadFile()["Oidc"].ToJsonString();
            var second = Start();
            var afterSecond = ReadFile()["Oidc"].ToJsonString();

            Assert.True(first.Oidc.IsActive);
            Assert.True(second.Oidc.IsActive);
            Assert.False(second.Oidc.AutoCreateUsers);
            Assert.Equal(TimeSpan.FromHours(1), second.Oidc.SessionLifetime);
            Assert.Equal(afterFirst, afterSecond);
            // The defaults of the keys the operator left out are filled in.
            Assert.Equal("SSO", (string)ReadFile()["Oidc"]["DisplayName"]);
            Assert.Equal("01:00:00", (string)ReadFile()["Oidc"]["SessionLifetime"]);
            Assert.DoesNotContain(Secret, File.ReadAllText(SettingsFile));
        }

        [Fact]
        public void RejectedValue_FileUnreadableAtSave_IsNotOverwritten()
        {
            File.WriteAllText(SettingsFile, """{ "Oidc": { "Enabled": true, "Authority": "https://sso.example.test/", "ClientId": "hsm", "AutoCreateUsers": "no" } }""");
            var server = Start();

            // A hand edit caught half-written: saving now could only write the default.
            const string halfWritten = """{ "Oidc": { "Enabled": tr""";
            File.WriteAllText(SettingsFile, halfWritten);

            server.ResaveSettings();

            Assert.Equal(halfWritten, File.ReadAllText(SettingsFile));
        }


        // One server start: the settings file as the JSON provider reads it, then the
        // environment-only values (the client secret, plus any extra keys of the test).
        private ServerConfig Start(params (string Key, string Value)[] environment)
        {
            var values = new Dictionary<string, string> { [OidcConfig.ClientSecretKey] = Secret };
            foreach (var (key, value) in environment)
                values[key] = value;

            var env = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            // Same order as Program: the environment first, the settings file over it.
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(environment.Length == 0 ? [] : ToPairs(environment))
                .SetBasePath(_directory)
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
                .Build();

            return new ServerConfig(configuration, SettingsFile, env);
        }

        private static IEnumerable<KeyValuePair<string, string>> ToPairs((string Key, string Value)[] values)
        {
            foreach (var (key, value) in values)
                yield return new(key, value);
        }

        private JsonNode ReadFile() =>
            JsonNode.Parse(File.ReadAllText(SettingsFile), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
    }
}
