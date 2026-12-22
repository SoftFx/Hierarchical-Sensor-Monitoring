using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Folders;
using HSMServer.Model.Configuration;
using HSMServer.Notifications;
using HSMServer.Notifications.Chats;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // The setting "VictoriaLogs address" on the Server tab (#2034): saved as an origin by an administrator, journaled, and
    // refused with its reason (nothing saved) for any other value.
    public sealed class ConfigurationControllerLogsAddressTests
    {
        private readonly LogsUiConfig _logsUi = new() { Address = "https://old.example.com" };
        private readonly Mock<IServerConfig> _config = new();
        private readonly List<JournalRecordModel> _records = [];
        private readonly JournalAppender _journal;


        public ConfigurationControllerLogsAddressTests()
        {
            _config.SetupGet(c => c.LogsUi).Returns(_logsUi);
            _config.SetupGet(c => c.Kestrel).Returns(new KestrelConfig());
            _config.SetupGet(c => c.ServerCertificate).Returns(new ServerCertificateConfig());
            _config.SetupGet(c => c.Telegram).Returns(new TelegramConfig());
            _config.SetupGet(c => c.LogStore).Returns(Store(bundled: true));

            var journal = new Mock<IJournalService>();
            journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(_records.Add);

            _journal = new JournalAppender(journal.Object, TimeProvider.System);
        }


        [Fact]
        public async Task AnAddress_IsSavedAsItsOrigin_AndJournaled()
        {
            var answer = await SaveAsync("  https://logs.example.com/ ");

            Assert.True(answer.ViewData.ModelState.IsValid);
            Assert.Equal("https://logs.example.com", _logsUi.Address);
            Assert.Equal("https://logs.example.com", ((ServerSettingsViewModel)answer.Model).LogsAddress);
            _config.Verify(c => c.ResaveSettings(), Times.Once);

            var record = Assert.Single(_records);
            Assert.Equal(("VictoriaLogs address", "https://old.example.com", "https://logs.example.com", JournalKinds.ServerSettings),
                         (record.PropertyName, record.OldValue, record.NewValue, record.Kind));
        }

        [Fact]
        public async Task AnEmptyAddress_PutsTheLinksBackOnHsmsOwnAddress()
        {
            await SaveAsync("");

            Assert.Equal(string.Empty, _logsUi.Address);
            Assert.Equal(("https://old.example.com", ""), (_records[0].OldValue, _records[0].NewValue));
        }

        [Theory]
        [InlineData("javascript:alert(1)")]
        [InlineData("https://logs.example.com/logs/")]
        [InlineData("https://user:secret@logs.example.com")]
        public async Task AnyOtherValue_IsRefusedWithItsReason_AndNothingIsSaved(string address)
        {
            var answer = await SaveAsync(address);

            Assert.False(answer.ViewData.ModelState.IsValid);
            Assert.NotEmpty(answer.ViewData.ModelState[nameof(ServerSettingsViewModel.LogsAddress)].Errors);
            Assert.Equal("https://old.example.com", _logsUi.Address);
            _config.Verify(c => c.ResaveSettings(), Times.Never);
            Assert.Empty(_records);
        }

        // Shown and saved only while the bundled store is on: a post without it leaves the stored value.
        [Fact]
        public async Task WithoutTheBundledStore_TheFieldIsNotShown_AndNotSaved()
        {
            _config.SetupGet(c => c.LogStore).Returns(Store(bundled: false));

            Assert.False(new ServerSettingsViewModel(_config.Object).ShowLogsAddress);

            var answer = await SaveAsync("javascript:alert(1)");

            Assert.True(answer.ViewData.ModelState.IsValid);
            Assert.Equal("https://old.example.com", _logsUi.Address);
            Assert.Empty(_records);
        }


        private async Task<PartialViewResult> SaveAsync(string address)
        {
            var chats = new Mock<IChatsManager>();
            var folders = new Mock<IFolderManager>();
            folders.Setup(f => f.GetValues()).Returns([]);

            using var slack = new HttpClient();
            using var mattermost = new HttpClient();
            await using var notifications = new NotificationsCenter(chats.Object, folders.Object, new Mock<ITreeValuesCache>().Object, _config.Object,
                new SlackNotificationChannel(chats.Object, slack), new MattermostNotificationChannel(chats.Object, mattermost));

            var controller = new ConfigurationController(_config.Object, notifications, null, null, null, _journal)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };

            var posted = new ServerSettingsViewModel(_config.Object) { LogsAddress = address };

            return Assert.IsType<PartialViewResult>(controller.SaveServerSettings(posted));
        }

        private static LogStoreConfig Store(bool bundled)
        {
            var root = new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(bundled ? """{ "LogStore": { "Mode": "Bundled" } }""" : "{}")))
                .Build();
            var store = LogStoreConfig.Bind(root.GetSection(LogStoreConfig.SectionName));

            Assert.Empty(store.Resolve("hsm.example.com", name => name == "HSM_LOGS_MODE" ? "bundled" : null));

            return store;
        }
    }
}
