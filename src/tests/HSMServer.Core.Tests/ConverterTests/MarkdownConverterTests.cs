using System;
using System.Text.RegularExpressions;
using HSMServer.Helpers;
using Xunit;

namespace HSMServer.Core.Tests.ConverterTests
{
    public class MarkdownConverterTests
    {
        [Theory]
        [InlineData("**жирный**", "*жирный*")]
        [InlineData("__жирный__", "*жирный*")]
        [InlineData("*курсив*", "_курсив_")]
        [InlineData("_курсив_", "_курсив_")]
        [InlineData("`код`", "`код`")]
        [InlineData("~~зачеркнутый~~", "~зачеркнутый~")]
        [InlineData("Текст со _*[]()~`>#+-=|{}.!", "Текст со \\_\\*\\[\\]\\(\\)\\~\\`\\>\\#\\+\\-\\=\\|\\{\\}\\.\\!")]
        [InlineData("[текст](https://example.com)", "[текст](https://example.com)")]
        [InlineData("**жирный _с курсивом_**", "*жирный \\_с курсивом\\_*")]
        [InlineData("", "")]
        [InlineData("   ", "   ")]
        [InlineData("_", "\\_")]
        [InlineData("*", "\\*")]
        [InlineData("**незакрытый", "\\*\\*незакрытый")]
        [InlineData("__", "\\_\\_")]
        [InlineData("**😊**", "*😊*")]
        [InlineData("_中文_", "_中文_")]
        [InlineData(@"\*", @"\*")]
        [InlineData(@"\\_", @"\\_")]
        [InlineData(@"\\\*", @"\\\*")]
        [InlineData(@"\**", @"\*\*")]
        [InlineData(@"\_italic\_", @"\_italic\_")]
        [InlineData(@"[A1] Value > 0", @"\[A1\] Value \> 0")]
        public void ConvertsCorrectly(string input, string expected)
        {
            var result = MarkdownHelper.ConvertToMarkdownV2($"<markdown>{input}</markdown>");
            Assert.Equal(expected, result);
        }


        [Theory]
        [InlineData("[product]<markdown>[link](ya.ru)</markdown>",@"\[product\][link](ya.ru)")]
        [InlineData("[]<>", @"\[\]<\>")]
        [InlineData("<>", @"<\>")]
        [InlineData("&lt;&gt;", @"<\>")]
        public void ConvertMessageToMarkdownV2(string input, string expected)
        {
            var result = MarkdownHelper.ConvertToMarkdownV2(input);
            Assert.Equal(expected, result);
        }

        // #1705: ToHtml renders into innerHTML on the alert paths (the
        // sensor-page action block and the test toast). The <markdown> spans
        // keep their whitelist; the text AROUND them is stripped of tags
        // (the ingestion sanitizer's own rules — markdown and br stay), so a
        // stored <script> or <img onerror> in a policy template becomes
        // inert text.
        [Fact]
        public void ToHtml_PlainHtmlOutsideMarkdownSpans_IsTagStripped()
        {
            var html = MarkdownHelper.ToHtml("pre <script>alert(1)</script> hello <img src=x onerror=alert(2)> post").ToString();

            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("hello", html, StringComparison.Ordinal);
            Assert.Contains("alert(1)", html, StringComparison.Ordinal); // the TEXT survives, inert
        }

        [Fact]
        public void ToHtml_MarkdownSpans_StillConvert()
        {
            var html = MarkdownHelper.ToHtml("see <markdown>**bold** [link](https://example.com)</markdown> now").ToString();

            Assert.Contains("<strong>bold</strong>", html, StringComparison.Ordinal);
            Assert.Contains("href=\"https://example.com\"", html, StringComparison.Ordinal);
            Assert.Contains("see", html, StringComparison.Ordinal);
            Assert.Contains("now", html, StringComparison.Ordinal);
        }

        [Fact]
        public void ToHtml_PlainAngleBracket_IsEscaped()
        {
            var html = MarkdownHelper.ToHtml("value < 5").ToString();

            Assert.DoesNotContain("< 5", html, StringComparison.Ordinal);
            Assert.Contains("&lt; 5", html, StringComparison.Ordinal);
        }

        [Fact]
        public void ToHtml_MarkupFreePlainText_PassesThroughUnchanged()
        {
            // #1710 review: the hot callers are plain text with no markup —
            // with no '<' no tag can form, so the input skips the sanitizer
            // parse and comes back exactly as it went in (entities included:
            // already-encoded storage must not double-encode).
            const string plain = "plain text, 100% &amp; & more \U0001F525";

            Assert.Equal(plain, MarkdownHelper.ToHtml(plain).ToString());
        }

        // #1994: the HtmlSanitizer upgrade moved AngleSharp from 0.17.1 to
        // 1.x, where GHSA-pgww-w46g-26qg is fixed (mXSS through the
        // annotation-xml integration point). Through either path, the
        // <markdown> whitelist or the tag stripping around it, such a vector
        // may leave text, never a tag outside the whitelist, a handler or a
        // scripting URL.
        [Theory]
        [InlineData("<math><annotation-xml encoding=\"text/html\"><img src=x onerror=alert(1)></annotation-xml>")]
        [InlineData("<svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\">")]
        [InlineData("<svg><p><style><g title=\"</style><img src=x onerror=alert(1)>\">")]
        [InlineData("<markdown><svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\"></markdown>")]
        [InlineData("<markdown><a href=\"javascript:alert(1)\">x</a></markdown>")]
        [InlineData("<markdown>[x](javascript:alert(1))</markdown>")]
        [InlineData("<markdown><b onclick=alert(1)>x</b></markdown>")]
        public void ToHtml_ActiveContent_IsNotRendered(string input)
        {
            var html = MarkdownHelper.ToHtml(input).ToString();

            foreach (Match tag in Regex.Matches(html, "<[^>]*>?"))
            {
                Assert.True(Regex.IsMatch(tag.Value, @"^</?(b|strong|i|em|a|markdown|br)(\s[^>]*)?>$"), tag.Value);
                Assert.DoesNotMatch(@"\son\w+\s*=", tag.Value);
                Assert.DoesNotMatch(@"href\s*=\s*""\s*(?i:(javascript|vbscript|data)\s*):", tag.Value);
            }
        }
    }
}
