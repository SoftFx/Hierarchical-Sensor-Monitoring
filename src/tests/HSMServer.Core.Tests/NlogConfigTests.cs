using ModelContextProtocol;
using NLog;
using NLog.Config;
using NLog.Filters;
using NLog.Targets;
using NLog.Targets.Wrappers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace HSMServer.Core.Tests
{
    // Loads the real src/server/HSMServer/nlog.config the way NLog does at server startup
    // (#1470), with ThrowConfigExceptions so nothing is swallowed: a malformed file, an
    // unresolvable extension assembly (NLog.Web.AspNetCore for ${aspnet-*}, HSMServer for
    // ${hsm-redacted}), an unknown layout renderer (a typo in ${hsm-redacted}), or a
    // target property NLog 6 removed (e.g. enableArchiveFileCompression, dropped from
    // FileTarget and silently ignored at every server start before such a guard) would
    // otherwise surface only when the released app image boots, not here.
    public class NlogConfigTests
    {
        [Fact]
        public void NlogConfigLoadsTextTargetsOnly()
        {
            LoggingConfiguration config = LoadProductionConfig();

            // The server logs to exactly these three text targets, and to the container
            // output when Logs__Console asks for it (the test below); the structured
            // JSON target (and the log-store pipeline behind it) was removed by
            // ADR-0015 (#1594) and must not come back unnoticed. A new target must
            // consciously extend the retention contract below.
            var fileTargets = new[] { "errorfile", "allfile", "aspfile" }
                .Select(name => UnwrapFileTarget(config, name))
                .ToHashSet();
            Assert.Null(config.FindTargetByName("jsonfile"));
            Assert.All(
                config.LoggingRules.SelectMany(rule => rule.Targets).Where(target => target.Name != "console"),
                target => Assert.Contains(UnwrapTarget(target), fileTargets));

            // The Microsoft.AspNetCore* rule is final for framework logs (IgnoreFinal
            // in Release, LogFinal in Debug), which is what keeps per-request
            // framework Info noise (5-8 Info lines per HTTP request, dominated by
            // sensor ingestion) out of the text targets.
            var aspFileRule = config.LoggingRules.Single(r => r.LoggerNamePattern == "Microsoft.AspNetCore*" && r.Targets.Contains(config.FindTargetByName("aspfile")));
            Assert.Equal(FilterResult.IgnoreFinal, Assert.Single(aspFileRule.Filters.OfType<ConditionBasedFilter>()).Action);
        }

        // #1613: every expected MCP tool failure (bad arguments, an unknown id, a
        // write conflict) reaches the caller correctly as isError=true, but the
        // MCP SDK ALSO logs it at ERROR as "\"{tool}\" threw an unhandled
        // exception" from its ModelContextProtocol.Server.McpServer logger - one
        // test session alone produced 39 McpException + 5 ArgumentException such
        // entries, all client mistakes (the tools throw McpException; the SDK's
        // argument binder rejects bad arguments with ArgumentException). Those
        // entries must stay out of HSM-error-log.txt (the operator surface; noise
        // there hides real errors) while remaining observable in HSM-all-log.txt.
        // This drives the REAL rules end-to-end with the file targets swapped for
        // in-memory capture, so the filter's condition is evaluated, not just
        // asserted on paper.
        [Fact]
        public void ExpectedMcpToolFailuresStayOutOfTheErrorLog()
        {
            var factory = new LogFactory { ThrowConfigExceptions = true };
            LoggingConfiguration config = LoadProductionConfig(factory);

            // Swap each target's FileTarget (behind its async wrapper) for a
            // MemoryTarget: the configured rules and filters run unmodified and
            // nothing touches disk.
            var capture = new Dictionary<string, MemoryTarget>();
            foreach (var name in new[] { "errorfile", "allfile", "aspfile" })
            {
                var wrapper = Assert.IsAssignableFrom<WrapperTargetBase>(config.FindTargetByName(name));
                var memory = new MemoryTarget();
                wrapper.WrappedTarget = memory;
                capture[name] = memory;
            }
            factory.Configuration = config;

            // The exact entry the SDK produces for an expected tool failure:
            // ERROR + McpException from the ModelContextProtocol.Server.McpServer
            // logger. It must reach the general log but not the error log.
            var mcpServer = factory.GetLogger("ModelContextProtocol.Server.McpServer");
            mcpServer.Error(new McpException("The requested resource was not found."), "\"get_sensor\" threw an unhandled exception.");
            factory.Flush();
            Assert.Empty(capture["errorfile"].Logs);
            Assert.NotEmpty(capture["allfile"].Logs);

            // The other expected-failure arm: the SDK's argument binder rejecting
            // the caller's arguments (a missing required parameter) with an
            // ArgumentException - same logger, same ERROR entry.
            capture["errorfile"].Logs.Clear();
            capture["allfile"].Logs.Clear();
            mcpServer.Error(new ArgumentException("The arguments dictionary is missing a value for the required parameter 'sensorId'.", "arguments"), "\"get_sensor\" threw an unhandled exception.");
            factory.Flush();
            Assert.Empty(capture["errorfile"].Logs);
            Assert.NotEmpty(capture["allfile"].Logs);

            // A genuinely unexpected exception from the same logger IS an
            // operator error and keeps reaching the error log.
            capture["errorfile"].Logs.Clear();
            mcpServer.Error(new InvalidOperationException("boom"), "\"get_sensor\" threw an unhandled exception.");
            factory.Flush();
            Assert.NotEmpty(capture["errorfile"].Logs);

            // The filter is scoped to the SDK's tool-dispatch logger: an
            // McpException logged from anywhere else still lands in the error log.
            capture["errorfile"].Logs.Clear();
            factory.GetLogger("HSMServer.SomeComponent").Error(new McpException("boom"), "failed");
            factory.Flush();
            Assert.NotEmpty(capture["errorfile"].Logs);

            // MCP dispatch entries are not ASP.NET framework logs: the aspfile
            // rule (Microsoft.AspNetCore*) never picks them up.
            Assert.Empty(capture["aspfile"].Logs);
        }

        // Logs__Console=true repeats HSM-all-log.txt to the container output for a log shipper that reads containers.
        // Without it nothing is written there. The real rules run, with the targets behind the async wrappers swapped for
        // in-memory ones; the console's own layout is kept.
        [Theory]
        [InlineData(null, false)]
        [InlineData("false", false)]
        [InlineData("true", true)]
        [InlineData("True", true)]
        public void ConsoleRepeatsTheGeneralLogOnlyWhenAsked(string value, bool written)
        {
            const string variable = "Logs__Console";
            var previous = Environment.GetEnvironmentVariable(variable);
            var factory = new LogFactory { ThrowConfigExceptions = true };

            try
            {
                Environment.SetEnvironmentVariable(variable, value);

                LoggingConfiguration config = LoadProductionConfig(factory);
                var capture = new Dictionary<string, MemoryTarget>();
                foreach (var name in new[] { "errorfile", "allfile", "aspfile", "console" })
                {
                    var wrapper = Assert.IsAssignableFrom<WrapperTargetBase>(config.FindTargetByName(name));
                    var real = Assert.IsAssignableFrom<TargetWithLayout>(UnwrapTarget(wrapper));
                    wrapper.WrappedTarget = capture[name] = new MemoryTarget { Layout = real.Layout };
                }
                factory.Configuration = config;

                var material = HSMServer.Authentication.ApiTokenMaterial.Generate();
                var secret = HSMServer.Authentication.ApiTokenMaterial.FormatToken(material.TokenId, material.Secret);
                var logger = factory.GetLogger("HSMServer.SomeComponent");
                logger.Info("started");
                logger.Error(new InvalidOperationException($"first line\nsecond line {secret}"), $"failed with \"{secret}\"");
                factory.Flush();

                var output = capture["console"].Logs;
                Assert.Equal(2, capture["allfile"].Logs.Count);
                Assert.Equal(written ? 2 : 0, output.Count);

                if (!written)
                    return;

                Assert.All(output, line => Assert.DoesNotContain('\n', line));
                Assert.All(output, line => Assert.DoesNotContain(secret, line));

                var info = JsonDocument.Parse(output[0]).RootElement;
                Assert.Equal("info", info.GetProperty("level").GetString());
                Assert.Equal("HSMServer.SomeComponent", info.GetProperty("logger").GetString());
                Assert.Equal("started", info.GetProperty("message").GetString());
                Assert.False(info.TryGetProperty("exception", out _));
                Assert.InRange(info.GetProperty("time").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));

                var error = JsonDocument.Parse(output[1]).RootElement;
                Assert.Equal("error", error.GetProperty("level").GetString());
                Assert.StartsWith("failed with", error.GetProperty("message").GetString());
                Assert.Contains("first line\nsecond line", error.GetProperty("exception").GetString());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
                factory.Shutdown();
            }
        }

        // The retention contract pinned from the 2026-10 dev incident (49 GiB in Logs/,
        // of which 22 GiB was a two-day event flood): NLog archives a file — and applies
        // maxArchiveFiles cleanup — only when it rotates a STATIC fileName. With a
        // ${shortdate}-dated fileName every day opens a new file and yesterday's file is
        // abandoned in Logs/ forever (no archive move, no cleanup; 566 such files had
        // accumulated on dev since January). Every target must therefore keep both
        // fileName and archiveFileName event-time-independent (no date renderer in
        // either), rotate daily AND at 100 MB, and cap the archive directory at 60
        // files (~6 GiB per target worst case).
        [Fact]
        public void FileTargetsRotateStaticNamesIntoBoundedArchives()
        {
            var config = LoadProductionConfig();

            var january = new LogEventInfo(LogLevel.Info, "NlogConfigTests", null) { TimeStamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) };
            var october = new LogEventInfo(LogLevel.Info, "NlogConfigTests", null) { TimeStamp = new DateTime(2026, 10, 23, 19, 30, 12, DateTimeKind.Utc) };

            foreach (var name in new[] { "errorfile", "allfile", "aspfile" })
            {
                var target = UnwrapFileTarget(config, name);

                var active = target.FileName.Render(january);
                Assert.Equal(active, target.FileName.Render(october));

                var archive = target.ArchiveFileName.Render(january);
                Assert.Equal(archive, target.ArchiveFileName.Render(october));
                Assert.Contains("Archives", archive);

                // DateAndSequence exists precisely for day+size rotation: unique
                // date+sequence archive names for the multiple same-day archives a
                // 100 MB size rotation produces (docker.md documents the naming).
                // Compared via ToString: the enum's type name moves between NLog
                // majors, its member names do not.
                Assert.Equal("DateAndSequence", target.ArchiveNumbering.ToString());
                Assert.Equal(FileArchivePeriod.Day, target.ArchiveEvery);
                Assert.Equal(60, target.MaxArchiveFiles);
                Assert.Equal(ArchiveRotationBytes, target.ArchiveAboveSize);
            }
        }

        // The same retention contract, pinned for src/module/HSMPingModule/nlog.config.
        // The module runs on NLog 5.2.2, and its config keeps enableArchiveFileCompression
        // - a FileTarget property NLog 6 removed - so its file cannot go through this
        // project's NLog 6 typed load (ThrowConfigExceptions would reject that attribute);
        // the attributes are asserted over the raw XML instead. Weaker than the render
        // test above (no january/october render), but it fails on exactly the regressions
        // that would bring unbounded Logs/ growth back to the module: a date renderer in
        // fileName (the ${shortdate} scheme ADR-0011 retired), a dropped archiveAboveSize,
        // or a loosened archive cap.
        [Fact]
        public void HsmPingModuleFileTargetsFollowRetentionContract()
        {
            var configXml = XDocument.Load(RepoFile("src/module/HSMPingModule/nlog.config"));
            var nlogNs = configXml.Root!.Name.Namespace;
            var fileTargets = configXml.Root!.Element(nlogNs + "targets")!
                .Elements(nlogNs + "target")
                .Where(t => (string?)t.Attribute(XName.Get("type", "http://www.w3.org/2001/XMLSchema-instance")) == "File")
                .ToList();

            // The module has exactly two File targets; a new one must consciously extend
            // this contract (or the test), not appear unnoticed.
            Assert.Equal(
                new[] { "allfile", "errorfile" },
                fileTargets.Select(t => (string?)t.Attribute("name")).OrderBy(n => n));

            foreach (var target in fileTargets)
            {
                Assert.Equal("DateAndSequence", (string?)target.Attribute("archiveNumbering"));
                Assert.Equal("Day", (string?)target.Attribute("archiveEvery"));
                Assert.Equal(ArchiveRotationBytes.ToString(), (string?)target.Attribute("archiveAboveSize"));
                Assert.Equal("60", (string?)target.Attribute("maxArchiveFiles"));

                // Static names: neither fileName nor archiveFileName may carry an
                // event-time renderer - a dated name abandons files instead of
                // rotating them (ADR-0011).
                foreach (var attributeName in new[] { "fileName", "archiveFileName" })
                {
                    var name = (string?)target.Attribute(attributeName);
                    Assert.NotNull(name);
                    Assert.DoesNotMatch(
                        new Regex(@"\$\{(shortdate|longdate|date|time)", RegexOptions.IgnoreCase),
                        name);
                }

                var archiveName = (string?)target.Attribute("archiveFileName");
                Assert.Contains("Archives", archiveName);
                Assert.Contains("{#}", archiveName);
            }
        }

        // Logs:RetentionDays (the delivery principle of ADR-0026): the server sets NLog's MaxArchiveDays on every file
        // target at startup (LogArchiveRetention), beside the 60-archive cap of nlog.config. This drives the REAL
        // targets - their file names, the NLog 6 archive naming (<name>_yyyy-MM-dd_NN.zip in Logs/Archives) and the
        // cleanup NLog runs when it opens a file - in a test folder, and shows that NLog applies BOTH limits:
        // - the age limit removes archives the count limit alone would keep (a handful of old archives);
        // - the count limit removes archives the age limit alone would keep (70 archives of yesterday).
        // Nothing else is touched: the old dated HSM-*-log-YYYY-MM-DD.txt files in Logs/ stay. The rotation is the
        // daily one, triggered by an active file of yesterday. NLog dates an archive by its creation time; on Linux
        // .NET has no settable birth time and reports the older of the change and modification times, which
        // SetCreationTimeUtc sets (the guard in Seed checks that the platform reports the age the test gave).
        [Fact]
        public void FileTargetsApplyBothTheAgeAndTheCountLimitToTheirArchives()
        {
            const int retentionDays = 3;

            // The age limit: archives 1..10 days old. Only the age limit can remove any of them (11 with the rotated file, cap 60).
            var aged = RunDailyRotation(retentionDays, (prefix, archives) =>
            {
                for (var age = 1; age <= 10; age++)
                    Seed(Path.Combine(archives, ArchiveName(prefix, LocalNoon(age), 0)), LocalNoon(age), "archive");
            });

            foreach (var (prefix, remaining) in aged)
            {
                for (var age = 1; age <= 10; age++)
                {
                    var name = ArchiveName(prefix, LocalNoon(age), 0);

                    // NLog compares calendar days and removes an archive more than retentionDays days old (age 4 and
                    // up here). Ages 3 and 4 sit on that boundary, which a run crossing midnight moves, and are not
                    // asserted.
                    if (age < retentionDays)
                        Assert.Contains(name, remaining);
                    else if (age > retentionDays + 1)
                        Assert.DoesNotContain(name, remaining);
                }

                Assert.True(remaining.Count < 60, $"{prefix}: {remaining.Count} archives left; the count limit must not have been needed");
            }

            // The count limit: 70 archives of yesterday, all inside the age limit. The rotation adds one, and NLog
            // keeps the newest 60 (the cap of nlog.config).
            var counted = RunDailyRotation(retentionDays, (prefix, archives) =>
            {
                for (var sequence = 1; sequence <= 70; sequence++)
                {
                    var time = LocalNoon(1).AddMinutes(sequence);
                    Seed(Path.Combine(archives, ArchiveName(prefix, time, sequence)), time, "archive");
                }
            });

            foreach (var (prefix, remaining) in counted)
            {
                Assert.Equal(60, remaining.Count);
                Assert.DoesNotContain(ArchiveName(prefix, LocalNoon(1).AddMinutes(1), 1), remaining);
                Assert.Contains(ArchiveName(prefix, LocalNoon(1).AddMinutes(70), 70), remaining);
            }
        }

        // nlog.config has autoReload: a reloaded configuration comes from the file, without the age limit. Install
        // applies it to the configuration active now and to every one NLog activates later.
        [Fact]
        public void RetentionIsAppliedAgainToAReloadedConfiguration()
        {
            var root = Path.Combine(Path.GetTempPath(), "hsm-nlog-reload-" + Guid.NewGuid().ToString("N"));
            var factory = new LogFactory { ThrowConfigExceptions = true };

            try
            {
                factory.Configuration = LoadProductionConfig(factory, root);

                Assert.Equal(3, HSMServer.Logging.LogArchiveRetention.Install(factory, 5).Count);
                Assert.Equal(5, UnwrapFileTarget(factory.Configuration, "allfile").MaxArchiveDays);

                var reloaded = LoadProductionConfig(factory, root);
                Assert.Equal(0, UnwrapFileTarget(reloaded, "allfile").MaxArchiveDays);

                factory.Configuration = reloaded;

                foreach (var name in new[] { "errorfile", "allfile", "aspfile" })
                    Assert.Equal(5, UnwrapFileTarget(factory.Configuration, name).MaxArchiveDays);
            }
            finally
            {
                factory.Shutdown();

                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        // Seeds every target's archives in a fresh folder, writes one event to each target with the production
        // configuration (MaxArchiveDays set by the server's own code), and returns each target's archives afterwards
        // by file-name prefix. Also checks that the rotation produced an archive with the real naming and left the
        // dated files alone.
        private static Dictionary<string, List<string>> RunDailyRotation(int retentionDays, Action<string, string> seedArchives)
        {
            var root = Path.Combine(Path.GetTempPath(), "hsm-nlog-retention-" + Guid.NewGuid().ToString("N"));
            var logs = Path.Combine(root, "Logs");
            var archives = Path.Combine(logs, "Archives");
            Directory.CreateDirectory(archives);

            var factory = new LogFactory { ThrowConfigExceptions = true };

            try
            {
                var production = LoadProductionConfig(factory, root);

                Assert.Equal(
                    new[] { "allfile", "aspfile", "errorfile" },
                    HSMServer.Logging.LogArchiveRetention.Apply(production, retentionDays).OrderBy(n => n));

                // One rule per target, so that one event reaches each; the targets themselves are the production ones.
                var routed = new LoggingConfiguration(factory);
                var prefixes = new Dictionary<string, string>();
                var probe = new LogEventInfo(LogLevel.Info, "probe", null);

                foreach (var name in new[] { "errorfile", "allfile", "aspfile" })
                {
                    var target = UnwrapFileTarget(production, name);
                    Assert.Equal(retentionDays, target.MaxArchiveDays);
                    Assert.Equal(60, target.MaxArchiveFiles);

                    var active = Path.GetFullPath(target.FileName.Render(probe));
                    Assert.Equal(Path.GetFullPath(logs), Path.GetDirectoryName(active));
                    var prefix = Path.GetFileNameWithoutExtension(active);
                    prefixes[name] = prefix;

                    seedArchives(prefix, archives);

                    // A dated file of the pre-ADR-0011 scheme: never removed by the server.
                    Seed(Path.Combine(logs, $"{prefix}-2025-01-02.txt"), DateTime.UtcNow.AddDays(-400), "dated");

                    // Yesterday's active file: the first write rotates it into Logs/Archives.
                    Seed(active, LocalNoon(1).AddHours(-1), "yesterday");

                    routed.AddRule(LogLevel.Trace, LogLevel.Fatal, target, $"retention.{name}");
                }

                factory.Configuration = routed;

                foreach (var name in prefixes.Keys)
                    factory.GetLogger($"retention.{name}").Info("after the rotation");

                factory.Flush();
                factory.Shutdown();

                var result = new Dictionary<string, List<string>>();

                foreach (var prefix in prefixes.Values)
                {
                    var archiveName = new Regex($@"^{Regex.Escape(prefix)}_\d{{4}}-\d{{2}}-\d{{2}}_\d{{2,}}\.zip$");
                    var remaining = Directory.GetFiles(archives, prefix + "*").Select(Path.GetFileName).ToList();

                    Assert.All(remaining, name => Assert.Matches(archiveName, name));
                    Assert.True(File.Exists(Path.Combine(logs, $"{prefix}-2025-01-02.txt")), $"{prefix}: the dated file was removed");

                    var current = File.ReadAllText(Path.Combine(logs, prefix + ".txt"));
                    Assert.Contains("after the rotation", current);
                    Assert.DoesNotContain("yesterday", current);

                    // Yesterday's active file was rotated, not overwritten: an archive holds it.
                    Assert.Contains(remaining, name => File.ReadAllText(Path.Combine(archives, name)) == "yesterday");

                    result[prefix] = remaining;
                }

                return result;
            }
            finally
            {
                factory.Shutdown();
                Directory.Delete(root, true);
            }
        }

        // The archive name NLog 6 gives nlog.config's archiveFileName="<prefix>-{#}.zip" with DateAndSequence and
        // archiveDateFormat yyyy-MM-dd: the legacy {#} is dropped and the suffix _{date}_{sequence:00} added. The
        // date is the local one, as NLog's default time source.
        private static string ArchiveName(string prefix, DateTime utc, int sequence) =>
            $"{prefix}_{utc.ToLocalTime():yyyy-MM-dd}_{sequence:00}.zip";

        // Noon of a local day, in UTC: every time the test seeds stays inside its local day, whatever the hour the
        // test runs at (NLog dates and ages archives by local calendar days).
        private static DateTime LocalNoon(int daysAgo) => DateTime.Today.AddDays(-daysAgo).AddHours(12).ToUniversalTime();

        private static void Seed(string path, DateTime time, string content)
        {
            File.WriteAllText(path, content);
            File.SetCreationTimeUtc(path, time);
            File.SetLastWriteTimeUtc(path, time);

            var reported = File.GetCreationTimeUtc(path);
            Assert.True(Math.Abs((reported - time).TotalMinutes) < 1,
                        $"This platform reports {reported:O} as the creation time of {path}, not the {time:O} the test set. " +
                        "NLog dates archives by it, so the test cannot give an archive an age here.");
        }

        // NLog's own diagnostics in both configs: errors only, to stderr, and no internal log file. The former
        // internalLogFile c:\temp\internal-nlog.txt at Info was never rotated, and on Linux it was created under that
        // literal name in the working directory. Asserted over the raw XML: loading it would change the process-global
        // InternalLogger (see LoadProductionConfig).
        [Theory]
        [InlineData("src/server/HSMServer/nlog.config")]
        [InlineData("src/module/HSMPingModule/nlog.config")]
        public void InternalLogStaysErrorsOnlyWithoutAFile(string relativePath)
        {
            var root = XDocument.Load(RepoFile(relativePath)).Root!;

            Assert.Equal("Error", (string?)root.Attribute("internalLogLevel"));
            Assert.Equal("true", (string?)root.Attribute("internalLogToConsoleError"));
            Assert.Null(root.Attribute("internalLogFile"));
            Assert.Null(root.Attribute("internalLogToConsole"));
        }

        // The 100 MB per-file rotation threshold pinned by the retention-contract test
        // above; the same value sits in every target's archiveAboveSize in nlog.config.
        private const long ArchiveRotationBytes = 104857600L;

        // Loads the real production config the way NLog does at server startup, with
        // ThrowConfigExceptions so nothing is swallowed: a malformed file, an
        // unresolvable extension assembly (NLog.Web.AspNetCore for ${aspnet-*},
        // HSMServer for ${hsm-redacted}), an unknown layout renderer, or a target
        // property NLog 6 removed would otherwise surface only when the released app
        // image boots, not here.
        //
        // The config's root element carries internalLog* attributes (level, console
        // output), and loading the file applies them to NLog's static
        // InternalLogger - process-global state that parallel test classes can
        // observe. So every internalLog* attribute is stripped from the XML before
        // the load: the test process is never touched, and no save/restore of the
        // InternalLogger is needed. The guard assertion fails loudly if an
        // internalLog* text is left, so the stripping cannot silently stop
        // matching. InternalLogStaysErrorsOnlyWithoutAFile pins the values.
        private static LoggingConfiguration LoadProductionConfig() =>
            LoadProductionConfig(new LogFactory { ThrowConfigExceptions = true });

        // The overload for tests that log THROUGH the loaded config: pass your
        // own factory, mutate the returned configuration (e.g. swap targets for
        // in-memory capture), then assign factory.Configuration = config so the
        // factory owns and initializes it.
        //
        // baseDirectory, when given, replaces ${basedir} so that the targets write under a test folder; nothing else of
        // the file changes.
        private static LoggingConfiguration LoadProductionConfig(LogFactory factory, string baseDirectory = null)
        {
            var configPath = RepoFile("src/server/HSMServer/nlog.config");
            var strippedXml = Regex.Replace(
                File.ReadAllText(configPath),
                @"\sinternalLog\w*\s*=\s*(""[^""]*""|'[^']*')",
                string.Empty);
            Assert.DoesNotContain("internalLog", strippedXml);

            if (baseDirectory is not null)
            {
                Assert.Contains("${basedir}", strippedXml);
                strippedXml = strippedXml.Replace("${basedir}", baseDirectory.Replace('\\', '/'));
            }

            using var reader = new StringReader(strippedXml);
            return new XmlLoggingConfiguration(reader, configPath, factory);
        }

        // The targets-level async="true" adds a wrapper on top of every target; walk it
        // down to the real FileTarget.
        private static Target UnwrapTarget(Target current)
        {
            for (var depth = 0; current is WrapperTargetBase wrapper && depth < 4; depth++)
                current = wrapper.WrappedTarget;
            return current;
        }

        private static FileTarget UnwrapFileTarget(LoggingConfiguration config, string name)
        {
            var current = config.FindTargetByName(name);
            Assert.NotNull(current);
            return Assert.IsType<FileTarget>(UnwrapTarget(current));
        }

        private static string RepoFile(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            var native = relative.Replace('/', Path.DirectorySeparatorChar);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, native);
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }

            throw new FileNotFoundException($"Could not locate '{relative}' above {AppContext.BaseDirectory}");
        }
    }
}
