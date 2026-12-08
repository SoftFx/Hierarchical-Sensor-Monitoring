using System;
using System.Text.RegularExpressions;
using Xunit;
using HSMServer.Core.Services;


namespace HSMServer.Core.Tests.ConverterTests
{
    public class HtmlSanitizerTests
    {

        [Theory]
        [InlineData("<","&lt;")]
        [InlineData("<a href='ya.ru'>link</a>", "link")]
        [InlineData("<b>link</b>", "link")]
        // #1994: a typical comment keeps its text; only the markup
        // characters are escaped.
        [InlineData("CPU usage is high", "CPU usage is high")]
        [InlineData("5 < threshold", "5 &lt; threshold")]
        [InlineData("a < b && c > d", "a &lt; b &amp;&amp; c &gt; d")]
        [InlineData("R&D department", "R&amp;D department")]
        [InlineData("https://example.com/path?a=1&b=2", "https://example.com/path?a=1&amp;b=2")]
        [InlineData(@"Path: C:\Program Files\HSM\log.txt", @"Path: C:\Program Files\HSM\log.txt")]
        // markdown and br are the two tags that survive.
        [InlineData("a<markdown>b</markdown>c", "a<markdown>b</markdown>c")]
        [InlineData("line1<br>line2", "line1<br>line2")]
        [InlineData("line1<br/>line2", "line1<br>line2")]
        [InlineData("line1<BR>line2", "line1<br>line2")]
        // The text of a removed tag survives, a tag with no text does not.
        [InlineData("pre <script>alert(1)</script> post", "pre alert(1) post")]
        [InlineData("<img src=x onerror=alert(1)>", "")]
        [InlineData("a<!--b-->c", "ac")]
        public void HtmlSanitizerTest(string input, string expected)
        {

            var result = HtmlSanitizerService.Sanitize(input);
            Assert.Equal(expected, result);
        }

        // #1994: the HtmlSanitizer upgrade moved AngleSharp from 0.17.1 to
        // 1.x, where GHSA-pgww-w46g-26qg is fixed (mXSS through the
        // annotation-xml integration point). Such a vector may leave text
        // behind, none of it may come back as a tag: markdown and br are the
        // only ones allowed.
        [Theory]
        [InlineData("<math><annotation-xml encoding=\"text/html\"><img src=x onerror=alert(1)></annotation-xml>")]
        [InlineData("<svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\">")]
        [InlineData("<svg><p><style><g title=\"</style><img src=x onerror=alert(1)>\">")]
        [InlineData("<svg></p><title><a id=\"</title><img src=1 onerror=alert(1)>\">")]
        [InlineData("<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\">")]
        [InlineData("<math><mtext><table><mglyph><style><!--</style><img title=\"--><img src=1 onerror=alert(1)>\">")]
        [InlineData("<template><script>alert(1)</script></template>after")]
        [InlineData("<markdown><svg></p><style><a id=\"</style><img src=1 onerror=alert(1)>\"></markdown>")]
        public void Sanitize_MutationVectors_LeaveNoTagButTheAllowedOnes(string input)
        {
            var result = HtmlSanitizerService.Sanitize(input);

            var withoutAllowedTags = Regex.Replace(result, "</?(markdown|br)>", string.Empty);
            Assert.DoesNotContain("<", withoutAllowedTags, StringComparison.Ordinal);
        }


    }
}
