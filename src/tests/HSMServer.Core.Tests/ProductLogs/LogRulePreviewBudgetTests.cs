using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Preview;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Linq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The rules preview's time (#2043): a pattern past its time limit costs at most a few limits per line, never one per
    /// rule and step, and the request's budget stops a line between its patterns.
    /// </summary>
    public sealed class LogRulePreviewBudgetTests
    {
        // A text no step matches, long enough that a pattern without a literal prefix scans it past a 1 ms limit.
        private static readonly string Long = new('a', 8_000_000);

        private static LogRuleSet Steps(int count, string pattern) =>
            new([], [new LogProductType
            {
                Name = "t",
                ParsingRules = [new LogParsingRule
                {
                    Id = "slow",
                    Steps = [.. Enumerable.Range(0, count).Select(_ => new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = pattern })],
                }],
            }]);


        [Fact]
        public void ALine_StopsAfterAFewTimeouts_NotOnePerStep()
        {
            var preview = new LogRulePreview(Steps(20, @"[a-z]+\d"), "t", redactCredentials: false, matchTimeout: TimeSpan.FromMilliseconds(1));

            var line = preview.Run(new LogPreviewInput { Message = Long, Application = "app", Log = "main" });

            var timeouts = line.Notes.Count(n => n.Contains("ran past its time limit", StringComparison.Ordinal));
            Assert.Equal(LogRulePreview.MaxTimeoutsPerLine, timeouts);
            Assert.Contains(line.Notes, n => n.Contains("the rest of its rules are not run", StringComparison.Ordinal));
            Assert.True(line.MaskingFailed);
            Assert.DoesNotContain(Long, line.Message ?? string.Empty);
        }

        [Fact]
        public void TheBudget_StopsALine_BetweenItsSteps()
        {
            // Every step matches (no timeout), each over the whole text: together far longer than the budget.
            var preview = new LogRulePreview(Steps(400, @"[a-z]+$"), "t", redactCredentials: false);
            using var budget = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            var started = DateTime.UtcNow;

            Assert.ThrowsAny<OperationCanceledException>(() => preview.Run(new LogPreviewInput { Message = Long, Application = "app", Log = "main" }, budget.Token));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        }

        [Fact]
        public void ABudgetAlreadySpent_PreviewsNothing()
        {
            var preview = new LogRulePreview(Steps(1, @"a"), "t");
            using var budget = new System.Threading.CancellationTokenSource();
            budget.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() => preview.Run(new LogPreviewInput { Message = "a" }, budget.Token));
        }
    }
}
