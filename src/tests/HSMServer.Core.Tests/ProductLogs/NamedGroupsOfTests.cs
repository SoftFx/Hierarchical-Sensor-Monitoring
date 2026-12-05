using HSMServer.Core.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The fields a regex parse step adds (#2042): the log catalog lists them, the validator reads the same groups.
    public class NamedGroupsOfTests
    {
        [Fact]
        public void BothSpellings_AreFound_InOrder_EachOnce()
        {
            Assert.Equal(["level", "thread", "msg"],
                ProductLogsValidator.NamedGroupsOf(@"^(?P<level>\w+) \[(?<thread>[^\]]+)\] (?P<msg>.*) (?P<level>x)?$"));
        }

        [Theory]
        [InlineData(@"^(\w+) (?:x)(?=y)(?!z)(?<=a)(?<!b)$")]
        [InlineData("")]
        [InlineData(null)]
        public void APatternWithoutNamedGroups_HasNone(string pattern)
        {
            Assert.Empty(ProductLogsValidator.NamedGroupsOf(pattern));
        }
    }
}
