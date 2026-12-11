using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Folders;
using HSMServer.Model.Configuration;
using HSMServer.Notifications;
using HSMServer.Notifications.Chats;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Moq;
using Telegram.Bot;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Xunit;

namespace HSMServer.Core.Tests.Notifications
{
    // #2164: a bot token pasted with spaces around it is saved trimmed, as the management
    // surface already saved it. The settings page stored the token as typed, and the Restart
    // after such a save ran on the padding. The bot is the runtime seam everywhere but in the
    // tests that run the save, the restart and the page's answer against the real TelegramBot.
    //
    // NLog-isolated: the save's action logs its changes.
    [Collection("NLog isolated")]
    public sealed class TelegramSettingsTrimTests
    {
        private const string Token = "110201543:AAE-token-value-zzzzzzzzzzzzzzzzzzzzzzzzz";
        private const string OtherToken = "220301543:AAE-other-token-yyyyyyyyyyyyyyyyyyyy";

        // The settings page's world: the stored settings behind the real configuration object,
        // and the journal.
        private readonly TelegramConfig _telegram = new() { BotName = "hsm_alerts_bot", BotToken = Token, IsRunning = true };

        private readonly Mock<IServerConfig> _config = new();

        private readonly List<JournalRecordModel> _records = [];

        private readonly JournalAppender _journal;


        public TelegramSettingsTrimTests()
        {
            _config.SetupGet(c => c.Telegram).Returns(_telegram);

            var journal = new Mock<IJournalService>();
            journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(record => _records.Add(record));

            _journal = new JournalAppender(journal.Object, TimeProvider.System);
        }


        // ---- what the page posts is saved trimmed ---------------------------------------

        // The issue's paste: a space on each side of the token, and a no-break space, which
        // looks like any other leading space on the page. The Telegram client takes an
        // ASCII-padded token for a well-shaped one and asks Telegram with the padding in the
        // address — answered 404; a no-break space before the id it refuses itself, by
        // throwing where the client is built.
        [Theory]
        [InlineData(" ")]
        [InlineData("\u00A0")]
        public async Task Save_ATokenPastedWithSpacesAroundIt_IsStoredTrimmed(string space)
        {
            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = $"{space}{Token}{space}", IsEnabled = true });

            Assert.Equal(Token, _telegram.BotToken);
        }

        // A padded repost of the stored token is the same setting: nothing is persisted and
        // nothing is journaled. Saved as typed, it replaced the token with the padded one.
        [Fact]
        public async Task Save_TheStoredTokenPostedWithSpacesAroundIt_ChangesNothing()
        {
            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = $" {Token} ", IsEnabled = true });

            Assert.Equal(Token, _telegram.BotToken);
            _config.Verify(c => c.ResaveSettings(), Times.Never);
            Assert.Empty(_records);
        }

        // The name goes the same way: the management surface trims it too, and the invitation
        // links are built from it.
        [Fact]
        public async Task Save_ANamePastedWithSpacesAroundIt_IsStoredTrimmed_AndJournaledTrimmed()
        {
            await Save(new TelegramSettingsViewModel { BotName = " hsm_oncall_bot ", BotToken = Token, IsEnabled = true });

            Assert.Equal("hsm_oncall_bot", _telegram.BotName);

            var record = Assert.Single(_records);
            Assert.Equal(("Bot name", "hsm_alerts_bot", "hsm_oncall_bot"), (record.PropertyName, record.OldValue, record.NewValue));
        }


        // A token made of spaces is an empty field: it clears the stored token, as an empty field
        // does, and asks for the bot's stop (#2100). Stored as typed, it was a token of spaces,
        // and the bot kept running until a Restart that could not start on it.
        [Fact]
        public async Task Save_ATokenMadeOfSpacesOnly_ClearsTheStoredToken_AndAsksForTheStop()
        {
            var stopped = false;

            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = "   ", IsEnabled = true },
                () => { stopped = true; return Task.FromResult(string.Empty); });

            Assert.Equal(string.Empty, _telegram.BotToken);
            Assert.True(stopped);

            var record = Assert.Single(_records);
            Assert.Equal(("Bot token", "set", "removed"), (record.PropertyName, record.OldValue, record.NewValue));
        }


        // ---- the issue's steps: Save, then Restart ---------------------------------------

        // Save stores the trimmed token and stops nothing — a replaced token leaves the running
        // client to the page's Restart. That start comes up on the token as it is stored, not
        // on the one with the padding.
        [Fact]
        public async Task Restart_AfterATokenPastedWithSpacesWasSaved_ComesUpOnTheTrimmedToken()
        {
            var client = new Mock<ITelegramBotClient>();
            AnswerTheStart(client);
            AnswerGetMe(client, new User { Username = "hsm_alerts_bot" });

            var chats = new Mock<IChatsManager>();
            chats.Setup(c => c.GetValues()).Returns([]);

            var builtFor = new List<string>();
            await using var bot = new TelegramBot(chats.Object, new Mock<IFolderManager>().Object, _telegram,
                token =>
                {
                    builtFor.Add(token);
                    return client.Object;
                });
            Assert.Equal(string.Empty, await bot.StartBotAsync());

            await Save(new TelegramSettingsViewModel { BotName = "hsm_alerts_bot", BotToken = $" {OtherToken} ", IsEnabled = true }, bot.StopBotAsync);

            Assert.True(bot.IsBotRunning);
            Assert.Equal(string.Empty, await bot.StartBotAsync());

            Assert.Equal([Token, OtherToken], builtFor);
        }


        // ---- what the page shows after the save -----------------------------------------

        // The page is drawn again from the save's answer, and it shows the settings as they were
        // saved. A field is drawn from the model state first, where a post keeps what the form
        // sent, and from the model only when the post's value is taken out: with the trimmed
        // settings in the model alone, the page went on showing the spaces the save had removed.
        [Fact]
        public async Task SaveTelegramSettings_AnswersThePageWithTheSettingsAsStored()
        {
            var chats = new Mock<IChatsManager>();
            var folders = new Mock<IFolderManager>();
            folders.Setup(f => f.GetValues()).Returns([]);

            using var slack = new HttpClient();
            using var mattermost = new HttpClient();
            await using var notifications = new NotificationsCenter(chats.Object, folders.Object, new Mock<ITreeValuesCache>().Object, _config.Object,
                new SlackNotificationChannel(chats.Object, slack), new MattermostNotificationChannel(chats.Object, mattermost));
            var posted = new TelegramSettingsViewModel { BotName = " hsm_oncall_bot ", BotToken = $" {OtherToken} ", IsEnabled = true };
            var controller = new ConfigurationController(_config.Object, notifications, null, null, null, _journal)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };

            // What model binding and validation make of the post, before the action runs: the
            // posted values, each marked valid as an entry without an error is left.
            foreach (var (key, value) in new[] { (nameof(TelegramSettingsViewModel.BotName), posted.BotName), (nameof(TelegramSettingsViewModel.BotToken), posted.BotToken) })
            {
                controller.ViewData.ModelState.SetModelValue(key, value, value);
                controller.ViewData.ModelState[key].ValidationState = ModelValidationState.Valid;
            }

            Assert.True(controller.ViewData.ModelState.IsValid);

            var answer = Assert.IsType<PartialViewResult>(await controller.SaveTelegramSettings(posted));

            // The partial as the action answers it — its model and its model state — rendered as
            // the MVC pipeline renders it.
            var html = await ViewRenderer.RenderAsync("~/Views/Configuration/_Telegram.cshtml", answer.ViewData.Model, new ClaimsPrincipal(),
                viewData: data => data.ModelState.Merge(answer.ViewData.ModelState));

            Assert.Equal(("hsm_oncall_bot", OtherToken), (ValueOf(html, "BotName"), ValueOf(html, "BotToken")));

            // What the page shows is what is stored.
            Assert.Equal(("hsm_oncall_bot", OtherToken), (_telegram.BotName, _telegram.BotToken));
        }

        // The value a field is drawn with.
        private static string ValueOf(string html, string id) =>
            Regex.Match(Regex.Match(html, $"<input\\b[^>]*\\bid=\"{id}\"[^>]*>").Value, "\\bvalue=\"([^\"]*)\"").Groups[1].Value;


        // The save as ConfigurationController.SaveTelegramSettings runs it: the posted form
        // against the stored settings, journaled under the signed-in user. The bot's stop is a
        // no-op unless a test hands in the bot's own.
        private Task<IReadOnlyList<TelegramSettingsChanges.Change>> Save(TelegramSettingsViewModel posted, Func<Task<string>> stopTheBot = null) =>
            TelegramSettingsChanges.Save(_config.Object, posted, "admin", _journal, stopTheBot ?? (() => Task.FromResult(string.Empty)));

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
