#if NET5_0_OR_GREATER
#nullable disable
#endif

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Client.Session;
using HSMDataCollector.Core;
using HSMDataCollector.LargeFiles;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMDataCollector.Tests.LargeFiles;
using Xunit;

namespace HSMDataCollector.Tests.Transport
{
    /// <summary>
    /// Large files through a real collector over a real WebSocket (#1888): the file connection as the wire contract says,
    /// against the scripted server's file side. The upload logic itself is tested in memory in <c>LargeFiles/</c>.
    /// </summary>
    public sealed class LargeFileSessionTests : IDisposable
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        private readonly string _root = Path.Combine(Path.GetTempPath(), "hsm-large-session-" + Guid.NewGuid().ToString("N").Substring(0, 12));

        public LargeFileSessionTests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            LargeFileHarness.Collect();

            try { Directory.Delete(_root, true); }
            catch (Exception) { }
        }

        private CollectorOptions OptionsFor(ScriptedSessionServer server) => new CollectorOptions
        {
            ServerAddress = server.ServerAddress,
            Port = server.Port,
            AccessKey = "large-file-key",
            ComputerName = "host",
            Module = "module",
            AllowPlaintextTransport = true,
            Transport = CollectorTransport.Session,
            PackageCollectPeriod = TimeSpan.FromMilliseconds(50),
            RequestTimeout = TimeSpan.FromSeconds(10),
            DataFolder = Path.Combine(_root, "data"),
            SessionTimings = new SessionTimings { MinBackoff = TimeSpan.FromMilliseconds(20), MaxBackoff = TimeSpan.FromMilliseconds(100) },
        };

        private string WriteFile(string name, int size, uint seed = 3)
        {
            var path = Path.Combine(_root, name);

            File.WriteAllBytes(path, SeededContent.Make(size, seed));
            return path;
        }

        [Fact]
        public void A_handed_file_is_stored_over_the_file_connection_and_the_connection_closes_before_the_session()
        {
            using (var server = new ScriptedSessionServer())
            using (var collector = new DataCollector(OptionsFor(server)))
            {
                server.AcceptFileUpgrades();

                var path = WriteFile("a.dmp", 65536 * 2 + 17);
                var content = File.ReadAllBytes(path);

                collector.Start().Wait();

                var task = collector.SendLargeFileAsync("dumps", path);

                Assert.True(task.Wait(Patience));
                Assert.Equal(LargeFileOutcome.Stored, task.Result.Outcome);
                Assert.True(task.Result.SourceDeleted);
                Assert.Equal(content, server.Files.StoredFile("a.dmp"));
                Assert.Equal("host/module/dumps", server.Files.Begins.Single().GetProperty("path").GetString());

                // The registration went on the session with the large file flag, before the begin.
                Assert.Contains(server.Requests, r => r.Op == "commands" && r.Body.Contains("\"Path\":\"host/module/dumps\"") && r.Body.Contains("\"DefaultAlertsOptions\":4"));
                Assert.Equal(server.SessionIds.Last(), server.FileUpgradeHeaders.Last()["X-Hsm-Session"]);

                collector.Stop().Wait();

                Assert.Contains(1000, server.FileCloses);
            }
        }

        [Fact]
        public void A_watched_folder_is_sent_through_the_collector()
        {
            using (var server = new ScriptedSessionServer())
            using (var collector = new DataCollector(OptionsFor(server)))
            {
                server.AcceptFileUpgrades();

                var folder = Path.Combine(_root, "dumps");

                Directory.CreateDirectory(folder);
                File.WriteAllBytes(Path.Combine(folder, "x.dmp"), SeededContent.Make(70000, 11));

                collector.Start().Wait();

                var watch = collector.WatchLargeFiles("dumps", folder, "*.dmp", new LargeFileOptions { SettleTime = TimeSpan.FromSeconds(1) });

                Assert.True(SpinWait.SpinUntil(() => watch.FilesStored == 1, Patience));
                Assert.Equal(SeededContent.Make(70000, 11), server.Files.StoredFile("x.dmp"));
                Assert.True(SpinWait.SpinUntil(() => !File.Exists(Path.Combine(folder, "x.dmp")), Patience));
            }
        }

        [Fact]
        public void A_server_without_file_connections_is_reported_and_the_file_waits()
        {
            using (var server = new ScriptedSessionServer())
            using (var collector = new DataCollector(OptionsFor(server)))
            {
                server.RefuseFileUpgrades(404);

                var path = WriteFile("a.dmp", 1000);

                collector.Start().Wait();

                var task = collector.SendLargeFileAsync("dumps", path);

                Assert.True(SpinWait.SpinUntil(() => server.RefusedFileUpgrades >= 1, Patience));
                Assert.False(task.Wait(500));
                Assert.True(File.Exists(path));
            }
        }

        [Fact]
        public void An_answer_that_never_comes_is_a_lost_connection_and_the_upload_continues()
        {
            using (var server = new ScriptedSessionServer())
            using (var collector = new DataCollector(OptionsFor(server)))
            {
                var path = WriteFile("a.dmp", 65536 * 3);
                var content = File.ReadAllBytes(path);

                server.AcceptFileUpgrades();
                server.Files.AnswerPieceNext(FileAnswer.Silent());
                collector.Start().Wait();

                var sender = (SessionDataSender)typeof(DataCollector).GetField("_dataSender", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(collector);

                sender.Files.AckDeadlineForTests = id => server.WhenFileRequestUnanswered(id);

                var task = collector.SendLargeFileAsync("dumps", path);

                Assert.True(task.Wait(Patience));
                Assert.Equal(LargeFileOutcome.Stored, task.Result.Outcome);
                Assert.Equal(content, server.Files.StoredFile("a.dmp"));
                Assert.True(server.FileConnections >= 2);
            }
        }

        private sealed class LongStopWait : LargeFileTimings
        {
            internal override TimeSpan StopWait => TimeSpan.FromSeconds(10);
        }

        // A late ack under load is not read as no ack (which would send the frame again, at-least-once, #1925): these tests
        // count list frames.
        private static CollectorOptions Unhurried(CollectorOptions options)
        {
            options.RequestTimeout = TimeSpan.FromMinutes(10);
            return options;
        }

        // A file value above a quarter of the session frame (65536 / 4) that still fits a frame: 20000 bytes of 'a' are 60000
        // bytes of JSON.
        private static int ListFramesWithTheValue(ScriptedSessionServer server) =>
            server.Accepted.Count(r => r.Op == "list" && r.Body.Contains("\"Value\":[97,97,97,97,97,97,97,97"));

        // A second, small value of the same sensor sent after the first reached a list frame: a value given back to the file
        // queue goes to its back, so a duplicate of the first would reach a list frame before this one does.
        private static void SendBarrierAndWait(ScriptedSessionServer server, IFileSensor file)
        {
            file.AddValue("b");
            Assert.True(SpinWait.SpinUntil(() => server.Accepted.Any(r => r.Op == "list" && r.Body.Contains("\"Value\":[98]")), Patience));
        }

        [Fact]
        public void A_routed_value_whose_registration_came_back_with_an_error_is_sent_in_a_list_frame_once()
        {
            using (var server = new ScriptedSessionServer { MaxFrameBytes = 65536 })
            using (var collector = new DataCollector(Unhurried(OptionsFor(server))))
            {
                server.AcceptFileUpgrades();
                server.RefuseRegistrationOf("host/module/session/quarter", "not this time");

                var file = collector.CreateFileSensor("session/quarter", "report");

                collector.Start().Wait();
                Assert.True(SpinWait.SpinUntil(() => server.Requests.Any(r => r.Op == "commands" && r.Body.Contains("session/quarter")), Patience));

                file.AddValue(new string('a', 20000));

                // The value reaching a list frame is the proof: a value handed back to the route again would never get there.
                Assert.True(SpinWait.SpinUntil(() => ListFramesWithTheValue(server) >= 1, Patience));
                SendBarrierAndWait(server, file);

                Assert.Equal(1, ListFramesWithTheValue(server));
                Assert.Equal(1, collector.LargeFileService.RoutesTaken);
                Assert.Equal(0, server.Files.BeginCount("report.txt"));
            }
        }

        [Fact]
        public void A_routed_value_whose_registration_is_not_acknowledged_in_60_s_is_sent_in_a_list_frame_once()
        {
            var timings = new VirtualTimings();

            using (var server = new ScriptedSessionServer { MaxFrameBytes = 65536 })
            {
                var options = Unhurried(OptionsFor(server));

                options.LargeFileTimings = timings;

                using (var collector = new DataCollector(options))
                {
                    server.AcceptFileUpgrades();

                    // Every registration faults: it is never acknowledged.
                    server.AckWith("commands", 500);

                    var file = collector.CreateFileSensor("session/quarter", "report");

                    collector.Start().Wait();
                    Assert.True(SpinWait.SpinUntil(() => server.Requests.Any(r => r.Op == "commands" && r.Body.Contains("session/quarter")), Patience));

                    file.AddValue(new string('a', 20000));

                    Assert.True(SpinWait.SpinUntil(() => collector.LargeFileService != null && collector.LargeFileService.RoutesTaken == 1, Patience));

                    for (var i = 0; i < 30; i++)
                        timings.Step(collector.LargeFileService.Wake);

                    Assert.Equal(0, ListFramesWithTheValue(server));

                    for (var i = 0; i < 40 && ListFramesWithTheValue(server) == 0; i++)
                        timings.Step(collector.LargeFileService.Wake);

                    Assert.True(SpinWait.SpinUntil(() => ListFramesWithTheValue(server) >= 1, Patience));
                    SendBarrierAndWait(server, file);

                    Assert.Equal(1, ListFramesWithTheValue(server));
                    Assert.Equal(1, collector.LargeFileService.RoutesTaken);
                }
            }
        }

        [Fact]
        public void A_routed_value_that_has_not_begun_at_a_stop_goes_in_a_list_frame_of_the_stop_drain()
        {
            using (var server = new ScriptedSessionServer { MaxFrameBytes = 65536 })
            using (var collector = new DataCollector(Unhurried(OptionsFor(server))))
            {
                server.AcceptFileUpgrades();

                // Every registration faults: the routed value waits for its acknowledgement and never begins.
                server.AckWith("commands", 500);

                var file = collector.CreateFileSensor("session/quarter", "report");

                collector.Start().Wait();
                Assert.True(SpinWait.SpinUntil(() => server.Requests.Any(r => r.Op == "commands" && r.Body.Contains("session/quarter")), Patience));

                file.AddValue(new string('a', 20000));

                Assert.True(SpinWait.SpinUntil(() => collector.LargeFileService != null && collector.LargeFileService.RoutesTaken == 1, Patience));
                Assert.Equal(0, ListFramesWithTheValue(server));

                collector.Stop().Wait();

                Assert.Equal(1, ListFramesWithTheValue(server));
                Assert.Equal(0, server.Files.BeginCount("report.txt"));
            }
        }

        [Fact]
        public void A_disposed_collector_with_a_watch_sends_a_routed_value_that_has_not_begun_and_a_small_one_in_the_drain()
        {
            using (var server = new ScriptedSessionServer { MaxFrameBytes = 65536 })
            {
                var options = Unhurried(OptionsFor(server));

                // The uploader's thread does not end at a stop while it has a watch: a stop that waited for it would wait its
                // whole bound, here widened past the dispose's drain budget (1 s).
                options.LargeFileTimings = new LongStopWait();

                var collector = new DataCollector(options);

                try
                {
                    server.AcceptFileUpgrades();

                    // Every registration faults: the routed value waits for its acknowledgement and never begins.
                    server.AckWith("commands", 500);

                    var folder = Path.Combine(_root, "watched");

                    Directory.CreateDirectory(folder);

                    var file = collector.CreateFileSensor("session/quarter", "report");

                    collector.Start().Wait();

                    // A watch keeps the uploader's thread: it does not end at the stop of the dispose.
                    collector.WatchLargeFiles("dumps", folder, "*.dmp");
                    Assert.True(SpinWait.SpinUntil(() => server.Requests.Any(r => r.Op == "commands" && r.Body.Contains("session/quarter")), Patience));

                    file.AddValue(new string('a', 20000));
                    Assert.True(SpinWait.SpinUntil(() => collector.LargeFileService != null && collector.LargeFileService.RoutedCount == 1, Patience));

                    file.AddValue("small");
                }
                finally
                {
                    // A terminal dispose drains within a second: the routed value given back must be in the file queue by then.
                    collector.Dispose();
                }

                Assert.Equal(1, ListFramesWithTheValue(server));
                Assert.Contains(server.Accepted, r => r.Op == "list" && r.Body.Contains("\"Value\":[115,109,97,108,108]"));
                Assert.Equal(0, server.Files.BeginCount("report.txt"));
            }
        }

        // #2013: the routed value a stop gives back is sent by the stop drain only. Were it given back while the file queue's
        // loop still runs, that loop would take it and send it, the stop would cancel that send after the server had stored
        // the frame, and the drain would send the value again. The stop is held right before the queue loops are stopped:
        // until the value was given back and the loop's frame reached the server, or, when the value is not given back
        // then (it waits for the loop's stop), for a while. The server stores that frame and holds its ack, so the stop's
        // cancellation always finds the send in flight.
        [Fact]
        public void A_routed_value_given_back_at_a_stop_is_sent_by_the_drain_only_and_never_by_the_live_file_loop()
        {
            using (var server = new ScriptedSessionServer { MaxFrameBytes = 65536 })
            {
                var collector = new DataCollector(Unhurried(OptionsFor(server)));

                try
                {
                    server.AcceptFileUpgrades();

                    // Every registration faults: the routed value waits for its acknowledgement and never begins.
                    server.AckWith("commands", 500);

                    var file = collector.CreateFileSensor("session/quarter", "report");

                    collector.Start().Wait();
                    Assert.True(SpinWait.SpinUntil(() => server.Requests.Any(r => r.Op == "commands" && r.Body.Contains("session/quarter")), Patience));

                    file.AddValue(new string('a', 20000));
                    Assert.True(SpinWait.SpinUntil(() => collector.LargeFileService != null && collector.LargeFileService.RoutedCount == 1, Patience));

                    server.HoldAcksOfListFramesCarrying("session/quarter", 1);

                    collector.BeforeQueueLoopsStopForTests = () => Task.Run(() =>
                    {
                        if (SpinWait.SpinUntil(() => collector.LargeFileService.RoutedCount == 0, TimeSpan.FromSeconds(2)))
                            SpinWait.SpinUntil(() => server.HeldAcks == 1, Patience);

                        // The drain's frame is answered at once.
                        server.HoldAcksOfListFramesCarrying("session/quarter", 0);
                    });
                }
                finally
                {
                    collector.Dispose();
                }

                Assert.Equal(1, ListFramesWithTheValue(server));
                Assert.Equal(0, server.Files.BeginCount("report.txt"));
            }
        }

        [Fact]
        public void A_collector_on_http_cannot_send_large_files_and_says_so()
        {
            var options = new CollectorOptions { AccessKey = "k", ServerAddress = "https://localhost", Port = 44399, Transport = CollectorTransport.Http };

            using (var collector = new DataCollector(options))
            {
                var path = WriteFile("a.dmp", 10);

                var result = collector.SendLargeFileAsync("dumps", path).Result;
                var watch = collector.WatchLargeFiles("dumps", _root, "*.dmp");

                Assert.Equal(LargeFileOutcome.Unavailable, result.Outcome);
                Assert.Contains("HTTP", result.Reason);
                Assert.Equal(LargeFileWatchState.Unavailable, watch.State);
                Assert.True(File.Exists(path));
            }
        }

        [Fact]
        public void A_value_given_back_to_a_stopped_file_queue_is_said_and_counted_at_dispose()
        {
            var options = new CollectorOptions { AccessKey = "k", ServerAddress = "https://localhost", Port = 44399, Transport = CollectorTransport.Http };
            var errors = new ErrorLog();
            var collector = new DataCollector(options);

            collector.AddCustomLogger(errors);

            // What a stop without a drain (a failed Start) gives back waits in the stopped file queue; a Dispose then loses it.
            var processor = (DataProcessor)typeof(DataCollector).GetField("_dataProcessor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(collector);

            processor.RequeueFile(new HSMSensorDataObjects.SensorValueRequests.FileSensorValue { Path = "report", Value = new System.Collections.Generic.List<byte> { 1, 2, 3 } });
            collector.Dispose();

            Assert.Single(errors.Errors, e => e.Contains("1 file value(s) were dropped") && e.Contains("disposed"));
        }

        private sealed class ErrorLog : HSMDataCollector.Logging.ICollectorLogger
        {
            private readonly System.Collections.Generic.List<string> _errors = new System.Collections.Generic.List<string>();

            internal string[] Errors
            {
                get
                {
                    lock (_errors)
                        return _errors.ToArray();
                }
            }

            public void Debug(string message) { }

            public void Info(string message) { }

            public void Error(string message)
            {
                lock (_errors)
                    _errors.Add(message);
            }

            public void Error(Exception ex) => Error(ex.ToString());
        }

        [Fact]
        public void A_disposed_collector_answers_without_throwing()
        {
            using (var server = new ScriptedSessionServer())
            {
                var collector = new DataCollector(OptionsFor(server));

                collector.Dispose();

                Assert.Equal(LargeFileWatchState.Disposed, collector.WatchLargeFiles("dumps", _root, "*.dmp").State);
                Assert.Equal(LargeFileOutcome.Cancelled, collector.SendLargeFileAsync("dumps", WriteFile("a.dmp", 10)).Result.Outcome);
            }
        }
    }
}
