using System;
using System.Linq;
using HSMServer.Core.ProductLogs.LogsQl;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The one LogsQL filter builder of product logs (#2042): the catalog's per-store filter now, the read gate's
    // mandatory filter (step 4, an HTTP header) and the sensors from logs (step 6) later.
    public class LogsQlFilterTests
    {
        [Fact]
        public void ANameFieldThatIsAStreamField_GivesTheStreamForm()
        {
            Assert.Equal("{product in (\"alpha\",\"beta\")}", LogsQlFilter.NameFilter("product", ["product", "host"], ["beta", "alpha"]));
        }

        [Fact]
        public void ANameFieldThatIsNoStreamField_GivesTheFieldForm()
        {
            Assert.Equal("\"service\":in(\"alpha\")", LogsQlFilter.NameFilter("service", ["host"], ["alpha"]));
        }

        [Theory]
        [InlineData("app.name")]
        [InlineData("app-name")]
        [InlineData("1app")]
        public void AFieldNameThatIsNoPlainIdentifier_IsNeverPutInTheStreamForm(string field)
        {
            var filter = LogsQlFilter.NameFilter(field, [field], ["alpha"]);

            Assert.Equal($"\"{field}\":in(\"alpha\")", filter);
        }

        [Fact]
        public void QuotesAndBackslashes_AreEscaped()
        {
            Assert.Equal("{product in (\"a\\\"b\",\"c\\\\d\")}", LogsQlFilter.NameFilter("product", ["product"], ["a\"b", "c\\d"]));
        }

        [Fact]
        public void EveryCharacterOutsidePrintableAscii_IsEscaped_SoTheFilterIsPrintableAscii()
        {
            var filter = LogsQlFilter.NameFilter("product", ["product"], ["Привет", "tab\there", "line\nbreak", "del\u007f", "emoji\U0001F600"]);

            Assert.All(filter, c => Assert.InRange(c, ' ', '~'));
            Assert.Contains("\\u041f\\u0440\\u0438\\u0432\\u0435\\u0442", filter);
            Assert.Contains("tab\\u0009here", filter);
            Assert.Contains("line\\u000abreak", filter);
            Assert.Contains("del\\u007f", filter);

            // A character outside the basic plane as one 8-digit escape: LogsQL unquotes like Go, which refuses the
            // halves of a surrogate pair written as two \u escapes.
            Assert.Contains("emoji\\U0001f600", filter);
        }

        [Fact]
        public void ALoneSurrogate_BecomesTheReplacementCharacter()
        {
            Assert.Equal("\"a\\ufffdb\"", LogsQlFilter.Quote("a\ud800b"));
        }

        [Fact]
        public void TheOrder_IsOrdinal_AndRepeatsGo()
        {
            var forward = LogsQlFilter.NameFilter("product", ["product"], ["b", "a", "B", "a"]);
            var backward = LogsQlFilter.NameFilter("product", ["product"], ["a", "B", "b"]);

            Assert.Equal("{product in (\"B\",\"a\",\"b\")}", forward);
            Assert.Equal(forward, backward);
        }

        [Fact]
        public void AnEmptyList_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => LogsQlFilter.NameFilter("product", ["product"], []));
        }

        [Fact]
        public void ANullName_OrField_IsRefused()
        {
            Assert.Throws<ArgumentException>(() => LogsQlFilter.NameFilter("product", ["product"], ["a", null]));
            Assert.ThrowsAny<ArgumentException>(() => LogsQlFilter.NameFilter("", ["product"], ["a"]));
        }

        [Fact]
        public void AStreamFieldListThatIsNull_GivesTheFieldForm()
        {
            Assert.Equal("\"product\":in(\"a\")", LogsQlFilter.NameFilter("product", null, ["a"]));
        }

        [Fact]
        public void Quote_EscapesTheFieldNameOfTheFieldFormToo()
        {
            var filter = LogsQlFilter.NameFilter("we\"ird", [], ["a"]);

            Assert.Equal("\"we\\\"ird\":in(\"a\")", filter);
            Assert.True(filter.All(c => c is >= ' ' and <= '~'));
        }
    }
}
