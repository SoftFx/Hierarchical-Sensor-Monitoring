using HSMServer.Core.LogStore;
using HSMServer.LogStore;
using HSMServer.ServerConfiguration;
using Microsoft.Extensions.Configuration;
using System;
using System.IO;
using System.Net.Security;
using System.Text;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The server side of the store connection at startup (#2036): the write login files HSM's Caddy would still load
    // although no configured class and tenant uses them, and the read client's connection handler.
    public sealed class LogStoreStartupTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsm-log-secrets-{Guid.NewGuid():N}");


        public void Dispose()
        {
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, recursive: true);
        }


        private static LogStoreOptions Bundled(string bundled)
        {
            var json = $$"""{ "LogStore": { "Mode": "Bundled", "Bundled": {{bundled}} } }""";
            var root = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
            var config = LogStoreConfig.Bind(root.GetSection(LogStoreConfig.SectionName));

            Assert.Empty(config.Resolve("hsm.example.com", name => name == LogStoreConfig.ModeVariable ? LogStoreConfig.BundledModeValue : null));

            return config.Options;
        }

        private void Files(params string[] names)
        {
            Directory.CreateDirectory(_folder);

            foreach (var name in names)
                File.WriteAllText(Path.Combine(_folder, name), "password");
        }


        [Fact]
        public void FindStaleWriteLogins_ListsTheLoginsOfRemovedClassesAndTenants()
        {
            // A tenant removed from Tenants and a class removed from Classes leave their files; Caddy keeps loading them.
            Files("logs-short-0-0", "logs-short-7-0", "logs-long-0-0", "short_read", "logs-short-x-0", "logs-short-0");

            var stale = LogStoreStartup.FindStaleWriteLogins(_folder, Bundled("""{ "Classes": "short", "Tenants": "0:0" }"""));

            Assert.Equal(["logs-long-0-0", "logs-short-7-0"], stale);
        }

        [Fact]
        public void FindStaleWriteLogins_NoneWhenEveryFileIsConfigured()
        {
            Files("logs-short-0-0", "logs-long-0-0", "logs-short-7-3", "logs-long-7-3");

            Assert.Empty(LogStoreStartup.FindStaleWriteLogins(_folder, Bundled("""{ "Tenants": "0:0,7:3" }""")));
        }

        [Fact]
        public void FindStaleWriteLogins_NoFolder_None()
        {
            Assert.Empty(LogStoreStartup.FindStaleWriteLogins(_folder, Bundled("""{ "Tenants": "0:0" }""")));
        }

        [Fact]
        public void PrimaryHandler_RenewsItsConnections_ChecksCertificates()
        {
            // The client lives in a singleton for the server's lifetime: its connections are renewed, so a store
            // whose address resolves elsewhere (a recreated container, a moved DNS name) is found again.
            using var handler = LogStoreStartup.CreatePrimaryHandler(Bundled("""{ "Tenants": "0:0" }"""));

            Assert.Equal(LogStoreStartup.ConnectionLifetime, handler.PooledConnectionLifetime);
            Assert.True(handler.PooledConnectionLifetime <= TimeSpan.FromMinutes(5));
            Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        }

        [Fact]
        public void PrimaryHandler_AllowUntrustedCertificate_AcceptsAnyCertificate()
        {
            var options = new LogStoreOptions { Mode = LogStoreMode.Existing, Targets = [], AllowUntrustedCertificate = true };

            using var handler = LogStoreStartup.CreatePrimaryHandler(options);

            Assert.Equal(LogStoreStartup.ConnectionLifetime, handler.PooledConnectionLifetime);
            Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
            Assert.True(handler.SslOptions.RemoteCertificateValidationCallback(null, null, null, SslPolicyErrors.RemoteCertificateChainErrors));
        }
    }
}
