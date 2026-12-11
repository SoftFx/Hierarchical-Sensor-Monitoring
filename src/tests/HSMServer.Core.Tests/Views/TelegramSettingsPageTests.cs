using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Model.Configuration;
using Xunit;
using User = HSMServer.Model.Authentication.User;

namespace HSMServer.Core.Tests.Views
{
    // #2164: the Telegram tab of the settings page draws the bot token masked, with a button to
    // show it — rendered with the compiled view, as the MVC pipeline does. The field stays a text
    // input: a password manager would take a type="password" field for a password of the site.
    public sealed class TelegramSettingsPageTests
    {
        private const string Token = "110201543:AAE-token-value-zzzzzzzzzzzzzzzzzzzzzzzzz";

        private readonly User _admin = new("admin") { IsAdmin = true };


        [Fact]
        public async Task TheBotToken_IsATextFieldDrawnMasked_WithAButtonToShowIt()
        {
            var html = await Render();

            var field = Tag(html, "input", "BotToken");
            var show = Tag(html, "button", "showBotToken");

            // The token is in the field as before: to be edited, and posted with the form. The
            // browser is told to keep what was typed into it before out of its suggestions.
            Assert.Contains($"value=\"{Token}\"", field);
            Assert.DoesNotContain("type=\"password\"", field);
            Assert.Contains("autocomplete=\"off\"", field);
            Assert.Contains("bot-token-masked", field);

            // The button submits nothing: showing the token saves nothing.
            Assert.Contains("type=\"button\"", show);
            Assert.Contains("aria-label=\"Show bot token\"", show);
        }


        private Task<string> Render() => ViewRenderer.RenderAsync("~/Views/Configuration/_Telegram.cshtml",
            new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = Token, IsEnabled = true }, _admin);

        // The opening tag of the element with the id, whatever its other attributes and their order.
        private static string Tag(string html, string tag, string id) =>
            Regex.Match(html, $"<{tag}\\b[^>]*\\bid=\"{id}\"[^>]*>").Value;
    }
}
