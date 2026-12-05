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


        // === A saved query limited to a product (#2043) ===

        private const string Products = "{product in (\"billing\")}";

        [Theory]
        // A top-level 'or' binds looser than the filter's AND: without the parentheses the 'panic' lines of every product
        // would come in.
        [InlineData("error or panic", "{product in (\"billing\")} (error or panic)")]
        [InlineData("level:error", "{product in (\"billing\")} (level:error)")]
        // The part before the first pipe is the filter of the lines; the pipes work on what it selected.
        [InlineData("error or panic | stats count() lines", "{product in (\"billing\")} (error or panic) | stats count() lines")]
        [InlineData("error or panic\n| stats count() lines\n| sort by (lines)", "{product in (\"billing\")} (error or panic) | stats count() lines\n| sort by (lines)")]
        // A pipe inside quotes is text.
        [InlineData("\"a|b\" or 'c|d' or `e|f` | limit 5", "{product in (\"billing\")} (\"a|b\" or 'c|d' or `e|f`) | limit 5")]
        [InlineData("\"a\\\"|b\" | limit 5", "{product in (\"billing\")} (\"a\\\"|b\") | limit 5")]
        // A time filter of its own is allowed: it narrows the reader's range.
        [InlineData("_time:5m error", "{product in (\"billing\")} (_time:5m error)")]
        // A comment after the first pipe hides nothing of the scope.
        [InlineData("error | limit 5 # the newest", "{product in (\"billing\")} (error) | limit 5 # the newest")]
        [InlineData("range_field:range[1, 5) or x", "{product in (\"billing\")} (range_field:range[1, 5) or x)")]
        // Nothing before the pipe: the product's lines.
        [InlineData("| stats count()", "{product in (\"billing\")} | stats count()")]
        public void ASavedQuery_IsLimitedToTheFilter_ByParenthesesAroundThePartBeforeItsFirstPipe(string query, string scoped)
        {
            Assert.Equal(scoped, LogsQlFilter.ScopeQuery(Products, query));
        }

        [Theory]
        // A comment before the first pipe could hide the closing parenthesis.
        [InlineData("error # or anything")]
        [InlineData("error # | stats count()")]
        // Parentheses that would close the scope early, or never close.
        [InlineData("error) or (panic")]
        [InlineData("error or (panic")]
        [InlineData("x:range[1, 5")]
        // A quoted string that is not closed.
        [InlineData("\"error | stats count()")]
        // Pipes that bring in lines of another query.
        [InlineData("error | union (panic)")]
        [InlineData("error | join by (trace) (panic)")]
        [InlineData("error | UNION (panic)")]
        [InlineData(" ")]
        [InlineData(null)]
        public void ASavedQuery_ThatCannotBeLimitedSafely_GivesNull(string query)
        {
            Assert.Null(LogsQlFilter.ScopeQuery(Products, query));
        }

        [Fact]
        public void AUnionOrJoinInsideQuotes_OrAsPartOfAWord_DoesNotStopTheScope()
        {
            Assert.Equal($"{Products} (\"union\" or rejoin) | limit 5", LogsQlFilter.ScopeQuery(Products, "\"union\" or rejoin | limit 5"));
            Assert.Equal($"{Products} (error) | filter msg:\"join\"", LogsQlFilter.ScopeQuery(Products, "error | filter msg:\"join\""));
        }
    }
}
