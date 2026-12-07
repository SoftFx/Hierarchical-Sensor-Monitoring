using HSMServer.Core.ProductLogs;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// A source written without an id keeps the id of the existing source it matches (#2102): the id is the host's Vector
    /// source id and its read positions, so a new one reads the whole journal or folder again. First a source equal in
    /// everything but the id, then one of the same kind, application and log; a match that is not one to one gives a new id.
    /// </summary>
    public sealed class SourceIdMatchingTests
    {
        private static LogSource Folder(string id, string application, string log, string path, params string[] include) =>
            new() { Id = id, Kind = LogSourceKind.Folder, Application = application, Log = log, Path = path, Include = include };

        private static LogSource Journal(string id, string application, string log, params string[] units) =>
            new() { Id = id, Kind = LogSourceKind.Journal, Application = application, Log = log, Units = units };

        private static LogSource EventLog(string id, string application, string log, params string[] channels) =>
            new() { Id = id, Kind = LogSourceKind.WindowsEventLog, Application = application, Log = log, Channels = channels };

        private static IReadOnlyList<LogSource> Normalize(IReadOnlyList<LogSource> sources, IReadOnlyList<LogSource> existing, bool ofType = false)
        {
            var errors = new ProductLogsValidator.Errors();
            var result = ProductLogsValidator.NormalizeSources(sources, ofType, errors, existing: existing);

            Assert.False(errors.Any, errors.ToString());
            return result;
        }

        private static IReadOnlyList<LogSource> WithoutIds(IEnumerable<LogSource> sources) => [.. sources.Select(s => s with { Id = null })];


        private static readonly IReadOnlyList<LogSource> Existing =
        [
            Folder("f-system", "system", "syslog", "/var/log", "syslog", "syslog.1"),
            Folder("f-auth", "system", "auth", "/var/log", "auth.log"),
            Journal("j-web", "web", "nginx", "nginx.service"),
            EventLog("e-app", "windows", "application", "Application"),
        ];


        [Fact]
        public void TheSameSourcesWithoutIds_KeepEveryId_InAnyOrder()
        {
            var result = Normalize(WithoutIds(Existing.Reverse()), Existing);

            Assert.Equal(Existing.Select(s => s.Id).Reverse(), result.Select(s => s.Id));
        }

        [Fact]
        public void TheSameSourcesWithoutIds_KeepEveryId_AlsoForAProductType()
        {
            var result = Normalize(WithoutIds(Existing), Existing, ofType: true);

            Assert.Equal(Existing.Select(s => s.Id), result.Select(s => s.Id));
        }

        [Fact]
        public void AChangedSource_OfTheSameKindApplicationAndLog_KeepsItsId()
        {
            var changed = Folder(null, "system", "auth", "/var/log", "auth.log", "auth.log.1") with { Exclude = ["*.gz"], DeleteUploaded = true };

            var result = Normalize([changed], Existing);

            Assert.Equal("f-auth", Assert.Single(result).Id);
        }

        [Theory]
        [InlineData("system", "secure")]
        [InlineData("security", "auth")]
        public void ASourceOfAnotherApplicationOrLog_GetsANewId(string application, string log)
        {
            var result = Normalize([Folder(null, application, log, "/var/log", "auth.log")], Existing);

            var id = Assert.Single(result).Id;
            Assert.DoesNotContain(id, Existing.Select(s => s.Id));
            Assert.Matches("^[0-9a-f]{32}$", id);
        }

        [Fact]
        public void ASourceOfAnotherKind_WithTheSameApplicationAndLog_GetsANewId()
        {
            var result = Normalize([Journal(null, "system", "auth", "ssh.service")], Existing);

            Assert.DoesNotContain(Assert.Single(result).Id, Existing.Select(s => s.Id));
        }

        [Fact]
        public void TwoExistingSourcesOfOneKey_AnUnchangedOneKeepsItsId_AChangedOneGetsANewId()
        {
            IReadOnlyList<LogSource> existing =
            [
                Folder("a", "app", "main", "/var/log/app", "*.log"),
                Folder("b", "app", "main", "/opt/app/logs", "*.log"),
            ];

            var result = Normalize([Folder(null, "app", "main", "/opt/app/logs", "*.log"), Folder(null, "app", "main", "/srv/app", "*.log")], existing);

            Assert.Equal("b", result[0].Id);
            Assert.DoesNotContain(result[1].Id, new[] { "a", "b" });
        }

        [Fact]
        public void TwoExistingSourcesOfOneKey_BothChanged_GetNewIds()
        {
            IReadOnlyList<LogSource> existing =
            [
                Folder("a", "app", "main", "/var/log/app", "*.log"),
                Folder("b", "app", "main", "/opt/app/logs", "*.log"),
            ];

            var result = Normalize([Folder(null, "app", "main", "/var/log/app", "*.txt")], existing);

            Assert.DoesNotContain(Assert.Single(result).Id, new[] { "a", "b" });
        }

        [Fact]
        public void TwoNewSourcesOfTheKeyOfOneExisting_BothChanged_GetNewIds()
        {
            var result = Normalize([Folder(null, "system", "auth", "/var/log", "auth.log.1"), Folder(null, "system", "auth", "/var/log", "auth.log.2")], Existing);

            Assert.All(result, s => Assert.DoesNotContain(s.Id, Existing.Select(e => e.Id)));
            Assert.NotEqual(result[0].Id, result[1].Id);
        }

        [Fact]
        public void TwoNewSourcesEqualToOneExisting_GetNewIds()
        {
            var same = Folder(null, "system", "auth", "/var/log", "auth.log");

            var errors = new ProductLogsValidator.Errors();
            var result = ProductLogsValidator.NormalizeSources([same, same], ofType: false, errors, existing: Existing);

            Assert.All(result, s => Assert.NotEqual("f-auth", s.Id));
        }

        [Fact]
        public void AListWithIds_IsTakenAsWritten()
        {
            var renamed = Existing.Select((s, i) => s with { Id = $"given-{i}" }).ToList();

            var result = Normalize(renamed, Existing);

            Assert.Equal(renamed.Select(s => s.Id), result.Select(s => s.Id));
        }

        [Fact]
        public void AnIdGivenToAnotherSource_IsNotTakenByASourceWithoutOne()
        {
            var result = Normalize([Journal("f-auth", "web", "nginx", "nginx.service"), Folder(null, "system", "auth", "/var/log", "auth.log")], Existing);

            Assert.Equal("f-auth", result[0].Id);
            Assert.DoesNotContain(result[1].Id, Existing.Select(s => s.Id));
        }

        [Fact]
        public void ASourceWithoutAnId_NeverTakesAConventionId()
        {
            IReadOnlyList<LogSource> existing =
            [
                new LogSource { Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention, IncludeNames = ["app"] },
            ];

            var result = Normalize([new LogSource { Kind = LogSourceKind.Containers, IncludeNames = ["app"] }], existing);

            Assert.False(LogSource.IsConventionId(Assert.Single(result).Id));
        }

        [Fact]
        public void WithoutExistingSources_EverySourceWithoutAnIdGetsANewOne()
        {
            var result = Normalize(WithoutIds(Existing), null);

            Assert.Equal(Existing.Count, result.Select(s => s.Id).Distinct().Count());
            Assert.All(result, s => Assert.DoesNotContain(s.Id, Existing.Select(e => e.Id)));
        }
    }
}
