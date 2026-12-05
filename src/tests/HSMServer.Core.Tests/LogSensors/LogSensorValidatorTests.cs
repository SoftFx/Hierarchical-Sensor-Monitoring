using System.Linq;
using HSMServer.Core.LogSensors;
using HSMServer.Core.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>The checks of a type's log-based sensors before they are saved (#2041, owner decision 3).</summary>
    public sealed class LogSensorValidatorTests
    {
        private static LogSensorDefinition Count(string name = "Errors", string filter = "level:error") =>
            new() { Name = name, Filter = filter, Stat = LogSensorStat.Count, PeriodMinutes = 5, WindowMinutes = 5 };

        private static string[] Problems(params LogSensorDefinition[] definitions)
        {
            var errors = new ProductLogsValidator.Errors();
            LogSensorValidator.Normalize(definitions, errors);
            return [.. errors.ToDictionary().Keys.Order()];
        }


        [Fact]
        public void Normalize_GivesMissingIds_WithoutTakingOneInUse()
        {
            var errors = new ProductLogsValidator.Errors();

            var result = LogSensorValidator.Normalize([Count("A"), Count("B") with { Id = "sensor-1" }, Count("C")], errors);

            Assert.False(errors.Any, errors.ToString());
            Assert.Equal(["sensor-2", "sensor-1", "sensor-3"], result.Select(d => d.Id));
        }

        [Theory]
        [InlineData("level:error")]
        [InlineData("msg:\"a | b\"")]
        [InlineData("msg:'_time:5m'")]
        [InlineData("msg:`x|y`")]
        [InlineData("msg:\"escaped \\\" | quote\"")]
        [InlineData("my_time:5")]
        [InlineData("")]
        [InlineData(null)]
        public void AFilter_WithAPipeOrATimeFilterOnlyInQuotes_IsAccepted(string filter) =>
            Assert.Null(LogSensorValidator.CheckFilter(filter));

        [Theory]
        [InlineData("error | stats count()", "pipe")]
        [InlineData("error|limit 1", "pipe")]
        [InlineData("_time:5m error", "_time")]
        [InlineData("error _time : 1h", "_time")]
        [InlineData("(_time:[2026-01-01, 2026-01-02))", "_time")]
        [InlineData("msg:\"open", "not closed")]
        [InlineData("msg:\"a\" | x:\"b\"", "pipe")]
        public void AFilter_WithAPipeOrATimeFilterOutsideQuotes_IsRefused(string filter, string reason) =>
            Assert.Contains(reason, LogSensorValidator.CheckFilter(filter));

        // The server puts the filter in parentheses after the window (_time:[S,E) (<filter>)): a filter that closes more than
        // it opened, or a comment ('#' to the end of the line, which can hide a parenthesis), would end the parentheses
        // early and OR lines outside the window in. Checked against VictoriaLogs v1.55.0: '#' outside quotes starts a
        // comment even inside a word; "..." and '...' take backslash escapes, `...` none.
        [Theory]
        [InlineData("level:error) OR * OR (level:error")]
        [InlineData("a) OR (b")]
        [InlineData("level:error)OR(*")]
        [InlineData("(a")]
        [InlineData("a)")]
        [InlineData("n:range[1, 2] ) OR * OR (x")]
        [InlineData("n:range[1, 2")]
        [InlineData("level:error # comment")]
        [InlineData("level:x#y")]
        [InlineData("level:error #(\n) OR * OR (level:error")]
        [InlineData("level:\"x\\\")y\") OR (z")]
        [InlineData("level:'x\\')y') OR (z")]
        public void AFilter_ThatCouldLeaveItsParentheses_IsRefused(string filter) =>
            // For that reason, not another (an unclosed quote, say).
            Assert.Matches(@"'\)'|'\('|'#'|range filter", LogSensorValidator.CheckFilter(filter) ?? string.Empty);

        [Theory]
        [InlineData("level:\"x)y\"")]
        [InlineData("level:'x)y'")]
        [InlineData("level:`x)y`")]
        [InlineData("level:\"x\\\")y\"")]
        [InlineData("level:'x\\')y'")]
        [InlineData("level:`x\\` (a)")]
        [InlineData("_msg:\"a)b # c\"")]
        [InlineData("level:in(error,info)")]
        [InlineData("n:range[1, 5) (a)")]
        [InlineData("n:RANGE(1, 5] OR n:len_range(1, 2)")]
        [InlineData("(a OR b) (c OR (d e))")]
        public void AFilter_WithParenthesesOrHashesOnlyInQuotes_OrBalanced_IsAccepted(string filter) =>
            Assert.Null(LogSensorValidator.CheckFilter(filter));

        [Fact]
        public void AFilter_OfMoreThan4KB_IsRefused()
        {
            Assert.Null(LogSensorValidator.CheckFilter(new string('a', LogSensorValidator.MaxFilterBytes)));
            Assert.NotNull(LogSensorValidator.CheckFilter(new string('a', LogSensorValidator.MaxFilterBytes + 1)));
            Assert.NotNull(LogSensorValidator.CheckFilter(new string('я', LogSensorValidator.MaxFilterBytes / 2 + 1)));
        }

        [Theory]
        [InlineData("latency_ms", true)]
        [InlineData("http.status", true)]
        [InlineData("a-b", true)]
        [InlineData("_hidden", false)]
        [InlineData("a b", false)]
        [InlineData("a\"b", false)]
        [InlineData("", false)]
        public void AField_IsAPlainName(string field, bool valid) =>
            Assert.Equal(valid, LogSensorValidator.FieldRegex().IsMatch(field));

        [Fact]
        public void Names_AreUniqueIgnoringCase_NotTheServersOwn_AndNoPathSeparators()
        {
            Assert.Equal(["sensors[1].name"], Problems(Count("Errors"), Count("errors")));
            Assert.Equal(["sensors[0].name"], Problems(Count("Credentials in logs")));
            Assert.Equal(["sensors[0].name"], Problems(Count("last line")));
            Assert.Equal(["sensors[0].name"], Problems(Count("a/b")));
            Assert.Equal(["sensors[0].name"], Problems(Count("a\\b")));
            Assert.Equal(["sensors[0].name"], Problems(Count(" padded")));
            Assert.Equal(["sensors[0].name"], Problems(Count(".hidden")));
            Assert.Equal(["sensors[0].name"], Problems(Count(new string('n', 65))));
            Assert.Empty(Problems(Count(new string('n', 64))));
        }

        [Fact]
        public void TheShapes_OfStatFieldPeriodAndWindow_AreChecked()
        {
            Assert.Equal(["sensors[0].field"], Problems(Count() with { Field = "x" }));
            Assert.Equal(["sensors[0].field"], Problems(Count() with { Stat = LogSensorStat.Avg }));
            Assert.Equal(["sensors[0].field"], Problems(Count() with { Stat = LogSensorStat.Max, Field = "bad field" }));
            Assert.Empty(Problems(Count() with { Stat = LogSensorStat.Rate }));
            Assert.Empty(Problems(Count() with { Stat = LogSensorStat.Rate, Field = "bytes" }));
            Assert.Equal(["sensors[0].periodMinutes"], Problems(Count() with { PeriodMinutes = 0 }));
            Assert.Equal(["sensors[0].periodMinutes"], Problems(Count() with { PeriodMinutes = 61, WindowMinutes = 61 }));
            Assert.Equal(["sensors[0].windowMinutes"], Problems(Count() with { PeriodMinutes = 10, WindowMinutes = 5 }));
            Assert.Equal(["sensors[0].windowMinutes"], Problems(Count() with { WindowMinutes = 1441 }));
            Assert.Empty(Problems(Count() with { PeriodMinutes = 60, WindowMinutes = 1440 }));
            Assert.Equal(["sensors[0].alert"], Problems(Count() with { Alert = new LogSensorAlert(LogSensorAlertOperation.GreaterThan, double.NaN) }));
            Assert.Equal(["sensors[0].stat"], Problems(Count() with { Stat = (LogSensorStat)42 }));
            Assert.Equal(["sensors[1].id"], Problems(Count("A") with { Id = "x" }, Count("B") with { Id = "x" }));
            Assert.Equal(["sensors[0].id"], Problems(Count("A") with { Id = "bad id" }));
        }

        [Fact]
        public void AtMost20_PerType()
        {
            Assert.Empty(Problems([.. Enumerable.Range(0, 20).Select(i => Count($"S{i}"))]));
            Assert.Equal(["sensors"], Problems([.. Enumerable.Range(0, 21).Select(i => Count($"S{i}"))]));
        }
    }
}
