using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Folders;
using HSMServer.Model.Configuration;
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
    // #2100: the settings page's Save can clear the stored token while the bot is up. A bot
    // has nothing to run on then, so the save stops it — once the settings and their records
    // have landed — and the log says how the stop went. The bot is the runtime seam
    // everywhere but in the one test that runs the save against the real TelegramBot.
    //
    // NLog-isolated: the stop's outcome is what these tests read out of the log.
    [Collection("NLog isolated")]
    public sealed class TelegramTokenClearedTests : IDisposable
    {
        private const string Token = "110201543:AAE-token-value-zzzzzzzzzzzzzzzzzzzzzzzzz";
        private const string OtherToken = "220301543:AAE-other-token-yyyyyyyyyyyyyyyyyyyy";

        private const string UncleanStop = "An error (Unauthorized) has been occurred while stopping the Bot. The client is dropped either way.";

        private readonly MemoryTarget _memory = new() { Layout = "${level:uppercase=true}|${message}|${exception:format=message}" };
        private readonly LoggingConfiguration _previous = LogManager.Configuration;

        // The settings page's world: the stored settings behind the real configuration object,
        // and the journal. What the save did, in the order it did it — one "journal" step
        // per record it left.
        private readonly TelegramConfig _telegram = new() { BotName = "hsm_alerts_bot", BotToken = Token, IsRunning = true };

        private readonly Mock<IServerConfig> _config = new();

        private readonly List<string> _steps = [];

        private readonly List<JournalRecordModel> _records = [];

        private readonly JournalAppender _journal;


        public TelegramTokenClearedTests()
        {
            LogManager.Setup().LoadConfiguration(cfg => cfg.ForLogger().WriteTo(_memory));

            _config.SetupGet(c => c.Telegram).Returns(_telegram);
            _config.Setup(c => c.ResaveSettings()).Callback(() => _steps.Add("persist"));

            var journal = new Mock<IJournalService>();
            journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(record =>
            {
                _steps.Add($"journal: {record.PropertyName}");
                _records.Add(record);
            });

            _journal = new JournalAppender(journal.Object, TimeProvider.System);
        }

        public void Dispose() => LogManager.Configuration = _previous;


        private string Logs => string.Join('\n', _memory.Logs);

        // Lines of one level, whatever case NLog names it in. Other suites log through the
        // same process-wide configuration while these run, so a test looks for its line among
        // them — by its words — and never at the list.
        private string[] Lines(string level) =>
            [.. _memory.Logs.Where(line => line.StartsWith(level + "|", StringComparison.OrdinalIgnoreCase))];

        private (string Old, string New) TokenRecord()
        {
            var record = _records.Single(r => r.PropertyName == "Bot token");

            return (record.OldValue, record.NewValue);
        }


        // ---- the stop is the save's last step, and only a cleared token asks for it -----------------

        // The page as the issue describes it: the name and the token are both cleared.
        [Fact]
        public async Task Save_ThatClearsTheToken_StopsTheBot_Last()
        {
            var changes = await Save(new TelegramSettingsViewModel { BotName = "", BotToken = "", IsEnabled = true });

            Assert.Equal(["persist", "journal: Bot token", "journal: Bot name", "stop"], _steps);
            Assert.Equal(string.Empty, _telegram.BotToken);
            Assert.Equal(("set", "removed"), TokenRecord());
            Assert.Equal(
                [("Bot token", "set", "removed"), ("Bot name", "hsm_alerts_bot", "")],
                changes.Select(c => (c.Record.Property, c.Record.OldValue, c.Record.NewValue)).ToList());
        }

        // Only a cleared token does. A kept one, a replaced one, a save that changes nothing
        // and a first setup that never had a token ask for no stop.
        [Theory]
        [InlineData(Token, Token, false)]
        [InlineData(Token, OtherToken, true)]
        [InlineData(Token, Token, true)]
        [InlineData(null, "", false)]
        public async Task Save_ThatDoesNotClearTheToken_StopsNothing(string stored, string posted, bool enabled)
        {
            _telegram.BotToken = stored;

            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = posted, IsEnabled = enabled });

            Assert.DoesNotContain("stop", _steps);
        }

        [Fact]
        public async Task Save_ThatClearsTheToken_OverTheRealBot_StopsTheStartedClient()
        {
            var client = new Mock<ITelegramBotClient>();
            AnswerTheStart(client);
            AnswerGetMe(client, new User { Username = "hsm_alerts_bot" });

            var chats = new Mock<IChatsManager>();
            chats.Setup(c => c.GetValues()).Returns([]);

            await using var bot = new TelegramBot(chats.Object, new Mock<IFolderManager>().Object, _telegram, _ => client.Object);
            Assert.Equal(string.Empty, await bot.StartBotAsync());

            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = "", IsEnabled = true }, bot.StopBotAsync);

            Assert.False(bot.IsBotRunning);
            Assert.Null(bot.UsernameOfRunningBot(Token));
            Assert.Contains(Lines("Info"), line => line.Contains("The Telegram bot token was cleared: the bot is stopped."));
            Assert.DoesNotContain(Token, Logs);
        }


        // ---- how the stop went ------------------------------------------------------------------------

        [Fact]
        public async Task Save_AClientThatDoesNotStopCleanly_IsSaidAtWarn_AndTheSaveStands()
        {
            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = "", IsEnabled = true },
                () => Task.FromResult(UncleanStop));

            Assert.Equal(string.Empty, _telegram.BotToken);
            Assert.Equal(["persist", "journal: Bot token"], _steps);
            Assert.Contains(Lines("Warn"), line => line.Contains(
                $"The Telegram bot token was cleared, but the bot did not stop cleanly: {UncleanStop}"));
            Assert.DoesNotContain(Token, Logs);
        }

        [Fact]
        public async Task Save_AStopThatThrows_IsSaidAtError_AndTheSaveStands()
        {
            // The save has landed by the time the bot is asked to stop: a failure there must
            // not answer "not saved" to the page.
            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = "", IsEnabled = true },
                () => Task.FromException<string>(new InvalidOperationException("the bot's internals")));

            Assert.Equal(string.Empty, _telegram.BotToken);
            Assert.Equal(["persist", "journal: Bot token"], _steps);
            Assert.Contains(Lines("Error"), line =>
                line.Contains("The Telegram bot token was cleared, but stopping the bot threw.") && line.Contains("the bot's internals"));
        }


        // The save as ConfigurationController.SaveTelegramSettings runs it: the posted form
        // against the stored settings, journaled under the signed-in user. The bot's stop
        // records itself, unless a test makes it answer something else.
        private Task<IReadOnlyList<TelegramSettingsChanges.Change>> Save(TelegramSettingsViewModel posted,
            Func<Task<string>> stopTheBot = null) =>
            TelegramSettingsChanges.Save(_config.Object, posted, "admin", _journal, stopTheBot ?? StoppedCleanly);

        private Task<string> StoppedCleanly()
        {
            _steps.Add("stop");

            return Task.FromResult(string.Empty);
        }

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
    }
}
