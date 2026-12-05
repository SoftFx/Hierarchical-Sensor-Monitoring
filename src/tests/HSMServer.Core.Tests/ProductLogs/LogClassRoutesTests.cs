using HSMServer.Core.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The class of an application and log on the server (#2042): the host configuration (step 3) and the log catalog
    // (step 7) read it from one helper, so the class the catalog names is the class the hosts write to.
    public class LogClassRoutesTests
    {
        private static readonly LogProductType Type = new()
        {
            Name = "gateway",
            ClassRoutes =
            [
                new LogClassRoute("audit*", "*", "long"),
                new LogClassRoute("*", "trace?", "debug"),
            ],
            DefaultClass = "mid",
        };


        [Fact]
        public void TheFirstMatchingRoute_Wins()
        {
            Assert.Equal("long", LogClassRoutes.ClassOf(Type, "audit-svc", "trace1", "short"));
            Assert.Equal("debug", LogClassRoutes.ClassOf(Type, "gateway", "trace1", "short"));
        }

        [Fact]
        public void NoRouteMatching_GivesTheDefaultPassedIn()
        {
            Assert.Equal("short", LogClassRoutes.ClassOf(Type, "gateway", "main", "short"));
            Assert.Equal("short", LogClassRoutes.ClassOf(null, "gateway", "main", "short"));
            Assert.Null(LogClassRoutes.ClassOf(null, "gateway", "main", null));
        }

        [Theory]
        [InlineData("*", "anything", true)]
        [InlineData("*", "", true)]
        [InlineData("gate*", "gateway", true)]
        [InlineData("gate*", "agate", false)]
        [InlineData("trace?", "trace1", true)]
        [InlineData("trace?", "trace12", false)]
        [InlineData("a.b", "a.b", true)]
        [InlineData("a.b", "axb", false)]
        [InlineData("a-b", "a-b", true)]
        public void Globs_MatchTheWholeValue_WithStarAndQuestionMark(string glob, string value, bool matches)
        {
            Assert.Equal(matches, LogClassRoutes.GlobMatches(glob, value));
        }
    }
}
