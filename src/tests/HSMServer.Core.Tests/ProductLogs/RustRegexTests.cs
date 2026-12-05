using HSMServer.Core.ProductLogs.Preview;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The translation of the rules' Rust patterns for the preview (#2043, D2): what it spells for .NET, and what it refuses
    // instead of evaluating differently from Vector. The refusals are answered per rule (ruleProblems), never as a failure.
    public sealed class RustRegexTests
    {
        [Theory]
        [InlineData(@"(?P<user>\w+)", @"(?<user>\w+)")]
        [InlineData(@"^a$", @"^a\z")]
        [InlineData(@"(?m)^a$", @"(?m)^a$")]
        [InlineData(@"[[:digit:]]+", @"[0-9]+")]
        [InlineData(@"\pL\x{e9}", @"\p{L}\u00E9")]
        [InlineData(@"(?-u:\d)", @"(?:[0-9])")]
        public void APatternBothEnginesReadAlike_IsTranslated(string rust, string dotnet)
        {
            Assert.True(RustRegex.TryTranslate(rust, out var translation, out var problem), problem);
            Assert.Equal(dotnet, translation.Pattern);
            Assert.True(RustRegex.TryCompile(rust, RustRegex.DefaultMatchTimeout, out _, out problem), problem);
        }

        [Theory]
        [InlineData(@"(?x) a b")]
        [InlineData(@"(?U)a+")]
        [InlineData(@"a\Z")]
        [InlineData(@"\<word\>")]
        [InlineData(@"[[a-z]&&[^aeiou]]")]
        [InlineData(@"(?-u:.)")]
        [InlineData(@"(?-u:\D)")]
        [InlineData(@"(?P<a>x)(?P<a>y)")]
        [InlineData(@"\x{1F600}")]
        public void APatternTheEnginesWouldReadDifferently_IsRefusedWithItsReason(string rust)
        {
            Assert.False(RustRegex.TryCompile(rust, RustRegex.DefaultMatchTimeout, out var compiled, out var problem));
            Assert.Null(compiled);
            Assert.False(string.IsNullOrWhiteSpace(problem));
        }

        [Fact]
        public void TheReplacement_ReadsGroupsAsRustDoes()
        {
            Assert.True(RustRegex.TryCompile(@"(?P<k>\w+)=(\w+)", RustRegex.DefaultMatchTimeout, out var compiled, out _));

            var match = compiled.Regex.Match("key=value");

            // ${name}, $N by Rust's numbering (the unnamed group is 2 in Rust, after the named one), $$, and a missing group as "".
            Assert.Equal("key:value $ []", compiled.Expand(match, "${k}:$2 $$ [$missing]"));
            // $2a names the group "2a", which does not exist.
            Assert.Equal("", compiled.Expand(match, "$2a"));
        }
    }
}
