using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Folders;
using HSMServer.Notifications;
using HSMServer.Notifications.Chats;
using HSMServer.ServerConfiguration;
using Moq;
using NLog;
using NLog.Config;
using NLog.Targets;
using Telegram.Bot;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Xunit;

namespace HSMServer.Core.Tests.Notifications
{
    // #2164: a start on a stored token the Telegram client refuses — one that is not shaped
    // like a token — answers the error like every failed start, instead of throwing past the
    // caller. The settings page's Restart surfaced it as an unhandled exception, and the start
    // at server boot, which nobody awaits, lost it altogether.
    //
    // NLog-isolated: the boot's start has no caller to show the message to, so the log is
    // where it says why the bot is not up.
    [Collection("NLog isolated")]
    public sealed class TelegramBotRefusedTokenTests : IDisposable
    {
        private const string Token = "110201543:AAE-token-value-zzzzzzzzzzzzzzzzzzzzzzzzz";

        private readonly MemoryTarget _memory = new() { Layout = "${level:uppercase=true}|${message}" };
        private readonly LoggingConfiguration _previous = LogManager.Configuration;

        private readonly Mock<IChatsManager> _chats = new();
        private readonly Mock<IFolderManager> _folders = new();


        public TelegramBotRefusedTokenTests()
        {
            LogManager.Setup().LoadConfiguration(cfg => cfg.ForLogger().WriteTo(_memory));

            // No Telegram binding exists: a start asks no chat.
            _chats.Setup(c => c.GetValues()).Returns([]);
        }

        public void Dispose() => LogManager.Configuration = _previous;


        private string Logs => string.Join('\n', _memory.Logs);

        // Lines of one level, whatever case NLog names it in. Other suites log through the
        // same process-wide configuration while these run, so a test looks for its line among
        // them — by its words — and never at the list.
        private string[] Lines(string level) =>
            [.. _memory.Logs.Where(line => line.StartsWith(level + "|", StringComparison.OrdinalIgnoreCase))];

        private static TelegramConfig ConfigWith(string token) =>
            new() { BotName = "hsm_alerts_bot", BotToken = token, IsRunning = true };

        // The part of a token that is the secret: after the colon, or the whole of a token
        // that has none.
        private static string SecretOf(string token) => token[(token.IndexOf(':') + 1)..];

        // The client a START needs beyond GetMe: SetMyCommands, the polling loop's GetUpdates
        // (nothing to deliver) and the stop's DeleteWebhook/Close.
        private static void AnswerTheStart(Mock<ITelegramBotClient> client)
        {
            client.Setup(c => c.SendRequest<bool>(It.IsAny<IRequest<bool>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            client.Setup(c => c.SendRequest<Update[]>(It.IsAny<IRequest<Update[]>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
        }

        private static void AnswerGetMe(Mock<ITelegramBotClient> client, User me) =>
            client.Setup(c => c.SendRequest<User>(It.IsAny<IRequest<User>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(me);


        // The client of the real factory — the one the server builds — refuses these in its
        // constructor, before any request leaves the server: an id that is not a number, one
        // longer than the client accepts, and one behind a no-break space, which looks like any
        // other leading space on the page.
        [Theory]
        [InlineData("not-a-token")]
        [InlineData("11020154301234567890:AAE-token-value")]
        [InlineData("\u00A0110201543:AAE-token-value")]
        public async Task StartBotAsync_AStoredTokenTheClientRefuses_AnswersTheError_InsteadOfThrowing(string storedToken)
        {
            // No factory is passed: the client is the real one, and the refusal the library's own.
            await using var bot = new TelegramBot(_chats.Object, _folders.Object, ConfigWith(storedToken));

            var message = await bot.StartBotAsync();

            Assert.Contains("error", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Bot token invalid", message);
            Assert.False(bot.IsBotRunning);
            Assert.Null(bot.UsernameOfRunningBot(storedToken));

            Assert.Contains(Lines("Error"), line => line.Contains("Bot token invalid"));
            Assert.DoesNotContain(SecretOf(storedToken), Logs);
            Assert.DoesNotContain(SecretOf(storedToken), message);
        }

        // A refused start leaves nothing a later start trips over: the token fixed, the bot
        // comes up on it.
        [Fact]
        public async Task StartBotAsync_AfterARefusedToken_TheBotComesUpOnAFixedOne()
        {
            var client = new Mock<ITelegramBotClient>();
            AnswerTheStart(client);
            AnswerGetMe(client, new User { Username = "hsm_alerts_bot" });

            var config = ConfigWith("not-a-token");
            await using var bot = new TelegramBot(_chats.Object, _folders.Object, config, token =>
                token == Token ? client.Object : throw new ArgumentException("Bot token invalid", "token"));

            Assert.NotEmpty(await bot.StartBotAsync());
            Assert.False(bot.IsBotRunning);

            config.BotToken = Token;

            Assert.Equal(string.Empty, await bot.StartBotAsync());
            Assert.True(bot.IsBotRunning);
            Assert.Equal("hsm_alerts_bot", bot.UsernameOfRunningBot(Token));
        }
    }
}
