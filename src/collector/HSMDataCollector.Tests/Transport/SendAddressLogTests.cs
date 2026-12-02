#if NET5_0_OR_GREATER
#nullable disable
#endif

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Client;
using HSMDataCollector.Client.HttpsClient;
using HSMDataCollector.Core;
using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using Xunit;

namespace HSMDataCollector.Tests.Transport
{
    /// <summary>
    /// #2006: what Start says about the server. One Info line per Start, written before anything
    /// is sent, names the address every route is built from and the transport of the collector:
    /// the line that connects a collector's log to a server when its values stop arriving.
    ///
    /// No server answers in these tests: the address comes from the options, not from a connection.
    /// Compiled into both collector test projects (net472 and net8.0 builds of the collector).
    /// </summary>
    public sealed class SendAddressLogTests
    {
        private const string LineStart = "The collector sends to ";

        private const string Address = "https://hsm.example.com:4433/api/sensors";


        private static CollectorOptions OptionsFor(string serverAddress, CollectorTransport transport)
        {
            return new CollectorOptions
            {
                ServerAddress = serverAddress,
                Port = 4433,
                AccessKey = "address-key",
                ClientName = "address-client",
                Transport = transport,
                // Nothing answers: a send that waits ends by this, not by the default timeout.
                RequestTimeout = TimeSpan.FromSeconds(2),
                PackageCollectPeriod = TimeSpan.FromMilliseconds(100),
            };
        }

        [Fact]
        public async Task Start_says_the_server_address_and_HTTP()
        {
            var logger = new RecordingLogger();

            using (var collector = new DataCollector(OptionsFor("hsm.example.com", CollectorTransport.Http)))
            {
                collector.AddCustomLogger(logger);

                await collector.Start();

                Assert.Equal("The collector sends to " + Address + " over HTTP.", Assert.Single(AddressLines(logger)));

                await collector.Stop();
            }
        }

        [Fact]
        public async Task Start_says_the_server_address_and_the_collector_session()
        {
            var logger = new RecordingLogger();

            using (var collector = new DataCollector(OptionsFor("hsm.example.com", CollectorTransport.Session)))
            {
                collector.AddCustomLogger(logger);

                await collector.Start();

                Assert.Equal("The collector sends to " + Address + " over the collector session.", Assert.Single(AddressLines(logger)));

                await collector.Stop();
            }
        }

        // UriBuilder keeps the userinfo of a ServerAddress, and so does every route built from it.
        // The log has the host alone: a credential has no business in a log line (the class of
        // problem #2003 had, a credential that reaches a log through a URL).
        [Fact]
        public async Task Start_line_carries_the_host_and_not_the_userinfo()
        {
            var logger = new RecordingLogger();

            using (var collector = new DataCollector(OptionsFor("https://user:password@hsm.example.com", CollectorTransport.Http)))
            {
                collector.AddCustomLogger(logger);

                await collector.Start();

                var line = Assert.Single(AddressLines(logger));

                Assert.Equal("The collector sends to " + Address + " over HTTP.", line);
                Assert.DoesNotContain("user", line);
                Assert.DoesNotContain("password", line);
                Assert.DoesNotContain("@", line);

                await collector.Stop();
            }
        }

        [Fact]
        public async Task Next_Start_after_a_Stop_says_the_address_again()
        {
            var logger = new RecordingLogger();

            using (var collector = new DataCollector(OptionsFor("hsm.example.com", CollectorTransport.Http)))
            {
                collector.AddCustomLogger(logger);

                await collector.Start();
                await collector.Stop();
                await collector.Start();

                Assert.Equal(2, AddressLines(logger).Count);

                await collector.Stop();
            }
        }

        // A collector built from the options of another one shares its session and starts nothing
        // itself: it says the line too, then that the session is another collector's.
        [Fact]
        public async Task Start_of_a_collector_that_shares_another_collectors_session_says_the_line_too()
        {
            var logger = new RecordingLogger();
            var options = OptionsFor("hsm.example.com", CollectorTransport.Session);

            using (var owner = new DataCollector(options))
            using (var sharer = new DataCollector(options))
            {
                sharer.AddCustomLogger(logger);

                await sharer.Start();

                Assert.Equal("The collector sends to " + Address + " over the collector session.", Assert.Single(AddressLines(logger)));
                Assert.Contains(logger.Infos, m => m.StartsWith("This collector uses the collector session of the collector that was created first", StringComparison.Ordinal));

                await sharer.Stop();
            }
        }

        // The obsolete Initialize(...) runs a collector through the same StartTransport.
        [Fact]
        public void Obsolete_Initialize_says_the_server_address_too()
        {
            var logger = new RecordingLogger();

#pragma warning disable CS0618 // the obsolete entry point is what this test covers
            using (var collector = new DataCollector(OptionsFor("hsm.example.com", CollectorTransport.Http)))
            {
                collector.AddCustomLogger(logger);

                collector.Initialize(false);

                Assert.Equal("The collector sends to " + Address + " over HTTP.", Assert.Single(AddressLines(logger)));
            }
#pragma warning restore CS0618
        }

        // With a custom sender the line still names the configured server. The sender is named as
        // what it is, and the note that follows says the Transport setting has no effect.
        [Fact]
        public async Task Start_with_a_custom_DataSender_names_the_sender()
        {
            var logger = new RecordingLogger();
            var options = OptionsFor("hsm.example.com", CollectorTransport.Session);
            options.DataSender = new SilentSender();

            using (var collector = new DataCollector(options))
            {
                collector.AddCustomLogger(logger);

                await collector.Start();

                Assert.Equal("The collector sends to " + Address + " over the custom DataSender it was given.", Assert.Single(AddressLines(logger)));
                Assert.Contains(logger.Infos, m => m.StartsWith("CollectorOptions.Transport = Session has no effect", StringComparison.Ordinal));

                await collector.Stop();
            }
        }

        // An address the collector cannot render costs the line, not the Start: with a custom
        // sender nothing else ever looked at the address.
        [Fact]
        public async Task Start_with_an_address_that_cannot_be_rendered_still_starts()
        {
            var logger = new RecordingLogger();
            var options = OptionsFor("ht tp://hsm.example.com", CollectorTransport.Http);
            options.DataSender = new SilentSender();

            using (var collector = new DataCollector(options))
            {
                collector.AddCustomLogger(logger);

                await collector.Start();
                await collector.Stop();

                Assert.Empty(AddressLines(logger));
                Assert.Contains(logger.Errors, e => e.IndexOf("could not say which server it sends to", StringComparison.Ordinal) >= 0);
                Assert.Contains(logger.Infos, m => m.IndexOf("-> Running", StringComparison.Ordinal) >= 0);
            }
        }


        private static List<string> AddressLines(RecordingLogger logger)
        {
            return logger.Infos.Where(m => m.StartsWith(LineStart, StringComparison.Ordinal)).ToList();
        }

        /// <summary>
        /// Accepts everything without a server: the collector under test sends through it, and
        /// nothing of these tests is about what it answers.
        /// </summary>
        private sealed class SilentSender : IDataSender
        {
            public void Dispose() { }

            public ValueTask<ConnectionResult> TestConnectionAsync() => new ValueTask<ConnectionResult>(ConnectionResult.Ok);

            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) => Ok();

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => Ok();

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => Ok();

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) => Ok();

            // The form for a sender that is not HTTP: the answered status, no response object.
            private static ValueTask<PackageSendingInfo> Ok()
                => new ValueTask<PackageSendingInfo>(new PackageSendingInfo(1, 200, null));
        }

        private sealed class RecordingLogger : ICollectorLogger
        {
            private readonly List<string> _infos = new List<string>();
            private readonly List<string> _errors = new List<string>();

            internal List<string> Infos
            {
                get
                {
                    lock (_infos)
                        return _infos.ToList();
                }
            }

            internal List<string> Errors
            {
                get
                {
                    lock (_errors)
                        return _errors.ToList();
                }
            }

            public void Debug(string message) { }

            public void Info(string message)
            {
                lock (_infos)
                    _infos.Add(message);
            }

            public void Error(string message)
            {
                lock (_errors)
                    _errors.Add(message);
            }

            public void Error(Exception ex)
            {
                lock (_errors)
                    _errors.Add(ex.ToString());
            }
        }
    }
}
