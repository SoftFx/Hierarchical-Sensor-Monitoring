using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HSMCommon.Model;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.Schedule;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Folders;
using HSMServer.Helpers;
using HSMServer.Model.Authentication;
using HSMServer.Model.FileSensors;
using HSMServer.Model.ManagementApi.SensorTree;
using HSMServer.Model.TreeViewModel;
using HSMServer.Notifications.Chats;
using HSMSensorDataObjects.HistoryRequests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;
using User = HSMServer.Model.Authentication.User;
using SensorStatus = HSMCommon.Model.SensorStatus;
using SensorModelFactory = HSMServer.Core.Tests.Infrastructure.SensorModelFactory;

namespace HSMServer.Core.Tests.Controllers
{
    // The file actions of the sensor page (#1886): the description of a file value without its bytes, a value found by
    // its time beyond the first 20, the list page by page, and the same answer for an unknown sensor and for a sensor
    // of a product the user may not see.
    public class HomeControllerFileTests
    {
        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IFolderManager> _folders = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<IAlertScheduleProvider> _schedules = new();
        private readonly Mock<IChatsManager> _chats = new();
        private readonly Mock<IApiTokenAuthorizationService> _tokenAuthorization = new();

        private readonly ProductModel _product =
            new(EntitiesFactory.BuildProductEntity(name: "files") with { Id = Guid.NewGuid().ToString() });

        private readonly ProductModel _hiddenProduct =
            new(EntitiesFactory.BuildProductEntity(name: "hidden") with { Id = Guid.NewGuid().ToString() });

        private readonly Dictionary<Guid, List<FileValue>> _rows = [];

        private readonly FakeLargeFiles _largeFiles = new();

        // Sensors whose history is being read by another reader: the cache answers them an empty page.
        private readonly HashSet<Guid> _busy = [];

        private readonly BaseSensorModel _sensor;
        private readonly BaseSensorModel _hidden;

        private static readonly DateTime Start = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);


        public HomeControllerFileTests()
        {
            _sensor = AddFileSensor(_product, "dumps");
            _hidden = AddFileSensor(_hiddenProduct, "secret");

            _cache.Setup(c => c.GetProducts()).Returns([_product, _hiddenProduct]);
            _cache.Setup(c => c.GetSensorValuesPage(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<RequestOptions>()))
                  .Returns((Guid id, DateTime from, DateTime to, int count, RequestOptions _) => _busy.Contains(id) ? Empty() : ReadRows(id, from, to, count));
            _cache.Setup(c => c.IsFileHistoryReadInProgress(It.IsAny<Guid>())).Returns((Guid id) => _busy.Contains(id));

            _users.Setup(u => u.GetUsers(It.IsAny<Func<User, bool>>())).Returns([]);
            _schedules.Setup(p => p.GetAllSchedules()).Returns([]);
            _chats.Setup(s => s.GetValues()).Returns([]);
        }


        [Fact]
        public void FileInfo_DescribesTheLastValue_WithoutItsBytes()
        {
            AddValues(_sensor, 1, extension: "csv", size: 1234);

            var result = Controller(Viewer()).GetFileInfo(Encode(_sensor));
            var info = Assert.IsType<FileInfoDto>(result.Value);

            Assert.Equal(1234, info.OriginalSize);
            Assert.Equal("csv", info.Extension);
            Assert.Equal("file0.csv", info.Name);
            Assert.False(info.IsLarge);

            // What the page's script reads, in the casing MVC writes, and no content.
            var json = JsonDocument.Parse(JsonSerializer.Serialize(info, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;

            Assert.True(json.TryGetProperty("time", out _));
            Assert.True(json.TryGetProperty("originalSize", out _));
            Assert.True(json.TryGetProperty("extension", out _));
            Assert.False(json.TryGetProperty("value", out _));
        }

        [Fact]
        public async Task EveryFileAction_AnswersAnUnknownAndAnInvisibleSensorTheSame()
        {
            AddValues(_hidden, 1);

            var viewer = Viewer();
            var unknown = SensorPathHelper.EncodeGuid(Guid.NewGuid());

            foreach (var id in new[] { unknown, Encode(_hidden), null, "not-a-guid" })
            {
                Assert.IsType<NotFoundResult>(await Controller(viewer).GetFile(id, 0));
                Assert.IsType<NotFoundResult>(await Controller(viewer).GetFileStream(id, 0));
                Assert.IsType<NotFoundResult>(Controller(viewer).GetFileInfo(id).Result);
                Assert.IsType<NotFoundResult>(await Controller(viewer).GetRecentFilesView(id));
                Assert.IsType<NotFoundResult>(await Controller(viewer).GetFilesPage(id, null));
            }

            // An admin sees every product.
            Assert.IsType<FileContentResult>(await Controller(Admin()).GetFile(Encode(_hidden), 0));
        }

        [Fact]
        public async Task GetFile_FindsAValueByItsTime_PastTheFirstTwenty()
        {
            AddValues(_sensor, 30);

            var oldest = _rows[_sensor.Id][0];

            var result = Assert.IsType<FileContentResult>(await Controller(Viewer()).GetFile(Encode(_sensor), oldest.Time.Ticks));
            Assert.Equal(oldest.Value, result.FileContents);

            Assert.IsType<NotFoundResult>(await Controller(Viewer()).GetFile(Encode(_sensor), oldest.Time.Ticks + 1));
        }

        [Fact]
        public async Task Pages_GoBackPastTwenty_NewestFirst_WithoutTheLastValue()
        {
            AddValues(_sensor, 45);

            var all = _rows[_sensor.Id].OrderByDescending(v => v.Time).ToList();
            var controller = Controller(Viewer());

            var first = PageOf(await controller.GetRecentFilesView(Encode(_sensor)));
            Assert.Equal(all.Skip(1).Take(20).Select(v => v.Time.Ticks), first.Rows.Select(r => r.TimeTicks));
            Assert.NotNull(first.OlderThanTicks);

            var second = PageOf(await controller.GetFilesPage(Encode(_sensor), first.OlderThanTicks));
            Assert.Equal(all.Skip(21).Take(20).Select(v => v.Time.Ticks), second.Rows.Select(r => r.TimeTicks));

            var third = PageOf(await controller.GetFilesPage(Encode(_sensor), second.OlderThanTicks));
            Assert.Equal(all.Skip(41).Select(v => v.Time.Ticks), third.Rows.Select(r => r.TimeTicks));
            Assert.Null(third.OlderThanTicks);
        }

        [Fact]
        public async Task Page_OfExactlyOnePage_HasNoOlderLink()
        {
            AddValues(_sensor, 21);

            var first = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));

            Assert.Equal(20, first.Rows.Count);
            Assert.Null(first.OlderThanTicks);
        }

        [Theory]
        [InlineData("report", "csv", "report.csv")]
        [InlineData("dump", "", "dump")]
        [InlineData("dump", null, "dump")]
        [InlineData("", "env", ".env")]
        [InlineData("archive", ".zip", "archive.zip")]
        [InlineData("backup.2026-11-25", "csv", "backup.2026-11-25.csv")]
        [InlineData("app.log", "1", "app.log.1")]
        [InlineData("x.dmp", "dmp", "x.dmp.dmp")]
        public void DisplayName_JoinsTheNameAndTheExtension(string name, string extension, string expected)
        {
            Assert.Equal(expected, HSMServer.Core.Extensions.FileValueNameExtensions.GetDisplayName(new FileValue { Name = name, Extension = extension }));
        }

        // A large value is split as an ordinary one: its name and extension join back into the original exactly.
        [Theory]
        [InlineData("dump.dmp", "dmp", "dump")]
        [InlineData("dump", null, "dump")]
        [InlineData("backup.tar.gz", "gz", "backup.tar")]
        [InlineData(".env", "env", "")]
        [InlineData("x.dmp.dmp", "dmp", "x.dmp")]
        [InlineData("name.", null, "name.")]
        public void ALargeValuesName_IsItsOriginalWithoutTheExtension(string original, string extension, string stem)
        {
            Assert.Equal(stem, HSMServer.Core.Extensions.FileValueNameExtensions.StemOf(original, extension));
            Assert.Equal(original, HSMServer.Core.Extensions.FileValueNameExtensions.GetDisplayName(new FileValue { Name = stem, Extension = extension }));
        }

        [Fact]
        public async Task ARow_CarriesTheClientsExtensionAsData_NotAsScript()
        {
            AddValues(_sensor, 2, extension: "x');alert(1)//");

            var page = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));
            var row = Assert.Single(page.Rows);

            // The row id is the time alone; the extension stays a value for a data-* attribute, and no preview.
            Assert.Matches("^file_row_[0-9]+$", row.RowId);
            Assert.Equal("x');alert(1)//", row.Extension);
            Assert.False(row.IsPreviewEnabled);
        }



        [Theory]
        [InlineData("verified", "none", true, LargeFileRowState.Packing, "being packed")]
        [InlineData("verified", "queued", true, LargeFileRowState.Packing, "being packed")]
        [InlineData("verified", "building", true, LargeFileRowState.Packing, "being packed")]
        [InlineData("verified", "waitingForRoom", true, LargeFileRowState.WaitingForRoom, "being packed (waiting for disk space)")]
        [InlineData("verified", "failed", true, LargeFileRowState.PackingFailed, "packing failed")]
        [InlineData("verified", "waitingForPassword", true, LargeFileRowState.WaitingForPassword, "waiting for the product's password")]
        // The product's password is asked before the builder: after a restart the builder may not know the file yet.
        [InlineData("verified", "none", false, LargeFileRowState.WaitingForPassword, "waiting for the product's password")]
        [InlineData("verified", "failed", false, LargeFileRowState.WaitingForPassword, "waiting for the product's password")]
        [InlineData("packed", "none", true, LargeFileRowState.Ready, "ready")]
        [InlineData("packed", "building", true, LargeFileRowState.Ready, "ready (being re-encrypted under the new password)")]
        public void AStoredFile_HasOneStateOnThePage(string state, string buildState, bool hasPassword, LargeFileRowState expected, string text)
        {
            var facts = new LargeFileStoredFacts
            {
                FileId = Guid.NewGuid(),
                State = state,
                BuildState = buildState,
                DownloadUrl = state == "packed" ? "/LargeFiles/Download/a/b" : null,
            };

            Assert.Equal((expected, text), FileSensorPageService.Decide(facts, hasPassword));
        }

        [Fact]
        public void AValueWithoutItsFile_IsMissing()
        {
            Assert.Equal((LargeFileRowState.Missing, "file is missing"), FileSensorPageService.Decide((LargeFileStoredFacts)null, true));
        }

        // Being checked only while the store checks; every piece in without a check, or no piece for longer than the lease,
        // waits for the collector (it left before its end, or the check failed) until the store removes the part.
        [Theory]
        [InlineData(0, 10, false, 10, LargeFileRowState.Uploading, "uploading, 0%", 0)]
        [InlineData(3, 10, false, 10, LargeFileRowState.Uploading, "uploading, 30%", 30)]
        [InlineData(4, 10, true, 10, LargeFileRowState.Checking, "being checked", 100)]
        [InlineData(10, 10, true, 10, LargeFileRowState.Checking, "being checked", 100)]
        [InlineData(10, 10, false, 10, LargeFileRowState.WaitingForCollector, "waiting for the collector to finish", 100)]
        [InlineData(3, 10, false, 600, LargeFileRowState.WaitingForCollector, "waiting for the collector, 30%", 30)]
        [InlineData(3, 10, true, 600, LargeFileRowState.Checking, "being checked", 100)]
        public void AnUpload_ShowsItsPercent_ItsCheck_OrThatItWaitsForItsCollector(long received, long total, bool checking, int secondsSinceLastPiece,
            LargeFileRowState expected, string text, int percent)
        {
            var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
            var upload = new LargeFileUploadFacts
            {
                PiecesReceived = received, PiecesTotal = total, IsChecking = checking,
                LastPieceUtc = now.AddSeconds(-secondsSinceLastPiece), StalledAfter = TimeSpan.FromSeconds(180),
            };

            Assert.Equal((expected, text, percent), FileSensorPageService.Decide(upload, now));
        }

        [Fact]
        public async Task AStalledUpload_ShowsItsLastPiece_AndWhenItIsRemoved_AndIsNotPolled()
        {
            var lastPiece = new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);

            _largeFiles.Uploads[_sensor.Id] =
            [
                new LargeFileUploadFacts
                {
                    FileId = Guid.NewGuid(), Name = "left.dmp", PiecesReceived = 2, PiecesTotal = 5,
                    LastPieceUtc = lastPiece, ExpiresUtc = lastPiece.AddDays(7), StalledAfter = TimeSpan.FromMinutes(3),
                },
            ];

            var controller = Controller(Viewer());
            var service = new FileSensorPageService(_cache.Object, _largeFiles) { Clock = () => lastPiece.AddHours(1) };
            var upload = Assert.Single((await service.GetPageAsync(_sensor.Id, Encode(_sensor), null, Viewer())).Uploads);

            Assert.Equal(LargeFileRowState.WaitingForCollector, upload.State);
            Assert.Equal((lastPiece, lastPiece.AddDays(7)), (upload.LastPieceUtc, upload.ExpiresUtc));
            Assert.NotNull(controller);
        }

        // S1: the history of one File sensor is read by one reader at a time; a refused read is "busy", never "none".
        [Fact]
        public async Task ABusyHistory_IsAnsweredAsBusy_NeverAsNoFiles()
        {
            AddValues(_sensor, 25);
            var oldest = _rows[_sensor.Id][0];

            _busy.Add(_sensor.Id);

            var file = Assert.IsType<ObjectResult>(await Controller(Viewer()).GetFile(Encode(_sensor), oldest.Time.Ticks));
            Assert.Equal(503, file.StatusCode);

            var stream = Assert.IsType<ObjectResult>(await Controller(Viewer()).GetFileStream(Encode(_sensor), oldest.Time.Ticks));
            Assert.Equal(503, stream.StatusCode);

            var older = Assert.IsType<ObjectResult>(await Controller(Viewer()).GetFilesPage(Encode(_sensor), oldest.Time.Ticks + 1));
            Assert.Equal(503, older.StatusCode);

            var first = Assert.IsType<ObjectResult>(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));
            Assert.Equal(503, first.StatusCode);

            // Once free, the same requests are served; an unknown time is still 404.
            _busy.Remove(_sensor.Id);

            Assert.IsType<FileContentResult>(await Controller(Viewer()).GetFile(Encode(_sensor), oldest.Time.Ticks));
            Assert.IsType<NotFoundResult>(await Controller(Viewer()).GetFile(Encode(_sensor), oldest.Time.Ticks + 1));
            Assert.IsType<PartialViewResult>(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));
        }

        [Fact]
        public void AFaultOfTheDownloadLog_AnswersTheRowWithAMessage_NotAnError()
        {
            var file = AddLarge(_sensor, "ready.dmp", 100);
            _largeFiles.Files[file.FileId] = new LargeFileStoredFacts { FileId = file.FileId, SensorId = _sensor.Id, State = "packed" };
            _largeFiles.DownloadsFault = new InvalidOperationException("the log is gone");

            var partial = Assert.IsType<PartialViewResult>(Controller(Manager()).GetLargeFileDownloads(Encode(_sensor), file.FileId));

            Assert.True(Assert.IsType<LargeFileDownloadsViewModel>(partial.Model).IsUnavailable);
        }

        [Fact]
        public async Task BidiControlCharacters_AreShownNeutralized()
        {
            var value = new FileValue
            {
                Time = Start.AddMinutes(-10), Name = "invoice\u202Efdp", Extension = "exe", Value = [1], OriginalSize = 1,
                Comment = "a\u2066b", Status = SensorStatus.Ok,
            };

            _rows[_sensor.Id].Add(value);
            _sensor.TryAddValue(value);
            AddValues(_sensor, 1);

            var row = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor))).Rows.Single(r => r.TimeTicks == value.Time.Ticks);

            Assert.DoesNotContain('\u202E', row.Name);
            Assert.Contains(HSMServer.Core.Extensions.DisplayTextExtensions.Neutralized, row.Name);
            Assert.DoesNotContain('\u2066', row.Comment);
        }

        [Fact]
        public async Task Uploads_AreOnTheFirstPageOnly_WithApplicationAndHostOrADash()
        {
            AddValues(_sensor, 30);

            _largeFiles.Uploads[_sensor.Id] =
            [
                new LargeFileUploadFacts { FileId = Guid.NewGuid(), Name = "app.dmp", Size = 1L << 30, PiecesReceived = 1, PiecesTotal = 4, Application = "TTS", Host = "10.0.0.7" },
                new LargeFileUploadFacts { FileId = Guid.NewGuid(), Name = "old.dmp", Size = 10, PiecesReceived = 0, PiecesTotal = 1 },
            ];

            var first = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));
            var second = PageOf(await Controller(Viewer()).GetFilesPage(Encode(_sensor), first.OlderThanTicks));

            Assert.Equal(["app.dmp", "old.dmp"], first.Uploads.Select(u => u.Name));
            Assert.Equal(("TTS", "10.0.0.7"), (first.Uploads[0].Application, first.Uploads[0].Host));
            Assert.Equal((FileValueRowViewModel.Unknown, FileValueRowViewModel.Unknown), (first.Uploads[1].Application, first.Uploads[1].Host));
            Assert.Equal("uploading, 25%", first.Uploads[0].StateText);
            Assert.Empty(second.Uploads);
        }

        // #2133, #2095: the first large file of a new sensor. The sensor has no value yet, so the description is empty (the
        // page's script must still load the list), and the list carries the upload; "No data" only without a value and an upload.
        [Fact]
        public async Task ASensorWithoutAValue_ListsItsUploadInProgress_AndSaysNoDataOnlyWithoutOne()
        {
            var controller = Controller(Viewer());
            var id = Encode(_sensor);

            Assert.IsType<EmptyResult>(controller.GetFileInfo(id).Result);

            var empty = PageOf(await controller.GetRecentFilesView(id));
            Assert.Empty(empty.Uploads);
            Assert.Empty(empty.Rows);
            Assert.True(empty.ShowNoData);

            _largeFiles.Uploads[_sensor.Id] =
            [
                new LargeFileUploadFacts
                {
                    FileId = Guid.NewGuid(), Name = "first.dmp", Size = 5L << 30, PiecesReceived = 3, PiecesTotal = 10,
                    LastPieceUtc = DateTime.UtcNow, StalledAfter = TimeSpan.FromMinutes(3),
                },
            ];

            var uploading = PageOf(await controller.GetRecentFilesView(id));
            var upload = Assert.Single(uploading.Uploads);

            Assert.Equal((LargeFileRowState.Uploading, "uploading, 30%"), (upload.State, upload.StateText));
            Assert.False(uploading.ShowNoData);

            // A sensor that holds a value never says "No data": its value is shown above the list.
            _largeFiles.Uploads.Remove(_sensor.Id);
            AddValues(_sensor, 1);

            var valued = PageOf(await controller.GetRecentFilesView(id));
            Assert.Empty(valued.Rows);
            Assert.False(valued.ShowNoData);
        }

        [Fact]
        public async Task AProductWithoutAPassword_SaysWhatIsMissing_AndLinksTheSettings_ToWhoCanSetIt()
        {
            _largeFiles.HasPassword = false;
            _largeFiles.Uploads[_sensor.Id] = [new LargeFileUploadFacts { FileId = Guid.NewGuid(), Name = "a.dmp", PiecesTotal = 2 }];

            var viewer = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));
            var manager = PageOf(await Controller(Manager()).GetRecentFilesView(Encode(_sensor)));
            var admin = PageOf(await Controller(Admin()).GetRecentFilesView(Encode(_sensor)));

            Assert.True(viewer.ShowPasswordMissing);
            Assert.Null(viewer.PasswordSettingsUrl);

            Assert.True(manager.ShowPasswordMissing);
            Assert.Equal(FileSensorPageService.ProductSettingsPath(_product.Id), manager.PasswordSettingsUrl);

            Assert.True(admin.ShowPasswordMissing);
            Assert.Equal(FileSensorPageService.ProductSettingsPath(_product.Id), admin.PasswordSettingsUrl);
        }

        [Fact]
        public async Task ThePasswordNotice_IsNotShown_WithAPassword_OrWithoutLargeFiles()
        {
            AddValues(_sensor, 3);

            _largeFiles.HasPassword = false;
            Assert.False(PageOf(await Controller(Manager()).GetRecentFilesView(Encode(_sensor))).ShowPasswordMissing);

            _largeFiles.HasPassword = true;
            _largeFiles.Uploads[_sensor.Id] = [new LargeFileUploadFacts { FileId = Guid.NewGuid(), Name = "a.dmp", PiecesTotal = 2 }];
            Assert.False(PageOf(await Controller(Manager()).GetRecentFilesView(Encode(_sensor))).ShowPasswordMissing);
        }


        [Theory]
        [InlineData("none", false, LargeFileRowState.Packing)]
        [InlineData("waitingForPassword", false, LargeFileRowState.Packing)]
        [InlineData("failed", false, LargeFileRowState.PackingFailed)]
        [InlineData("waitingForRoom", true, LargeFileRowState.WaitingForRoom)]
        public void ANotSecureFile_NeverWaitsForAPassword(string buildState, bool hasPassword, LargeFileRowState expected)
        {
            var facts = new LargeFileStoredFacts { FileId = Guid.NewGuid(), State = "verified", BuildState = buildState, IsSecure = false };

            Assert.Equal(expected, FileSensorPageService.Decide(facts, hasPassword).State);
        }

        [Fact]
        public async Task OnlySecureFiles_BringThePasswordNotice()
        {
            _largeFiles.HasPassword = false;
            _largeFiles.Uploads[_sensor.Id] = [new LargeFileUploadFacts { FileId = Guid.NewGuid(), Name = "big.csv", PiecesTotal = 2, IsSecure = false }];

            var page = PageOf(await Controller(Manager()).GetRecentFilesView(Encode(_sensor)));

            Assert.False(page.ShowPasswordMissing);
            Assert.Equal(FileSensorPageService.NotSecureKind, Assert.Single(page.Uploads).Kind);
        }

        [Fact]
        public async Task HundredsOfUploads_ListAPage_AndCountTheRest()
        {
            _largeFiles.Uploads[_sensor.Id] = Enumerable.Range(0, 300)
                .Select(i => new LargeFileUploadFacts { FileId = Guid.NewGuid(), Name = $"f{i}.bin", PiecesTotal = 1, IsSecure = false })
                .ToList();

            var page = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));

            Assert.Equal(FileSensorPageService.PageSize, page.Uploads.Count);
            Assert.Equal(300 - FileSensorPageService.PageSize, page.MoreUploads);
        }


        [Fact]
        public async Task ALargeLastValue_IsDescribed_NeverServedAsAFile_AndStaysInTheList()
        {
            AddValues(_sensor, 2);
            var large = AddLarge(_sensor, "app.dmp", 8L << 30);

            var controller = Controller(Admin());
            var id = Encode(_sensor);

            Assert.IsType<NotFoundResult>(await controller.GetFile(id, 0));
            Assert.IsType<NotFoundResult>(await controller.GetFileStream(id, 0));
            Assert.IsType<NotFoundResult>(await controller.GetFile(id, large.Time.Ticks));

            var info = Assert.IsType<FileInfoDto>(controller.GetFileInfo(id).Value);
            Assert.True(info.IsLarge);
            Assert.Equal("app.dmp", info.Name);
            Assert.Equal(8L << 30, info.OriginalSize);

            // Not taken out of the list as an ordinary last value is: the list shows its state and its download.
            var page = PageOf(await controller.GetRecentFilesView(id));
            Assert.Equal(large.Time.Ticks, page.Rows[0].TimeTicks);
            Assert.True(page.Rows[0].IsLarge);
            Assert.False(page.Rows[0].IsPreviewEnabled);
        }

        [Fact]
        public async Task ALargeRow_ShowsItsKind_State_Origin_AndDownload_AndItsDownloadsToManagersOnly()
        {
            var ready = AddLarge(_sensor, "ready.dmp", 100);
            var waiting = AddLarge(_sensor, "waiting.dmp", 100);
            var routed = AddLarge(_sensor, "big.csv", 100);
            var missing = AddLarge(_sensor, "gone.dmp", 100);
            AddValues(_sensor, 1);

            _largeFiles.HasPassword = false;
            _largeFiles.Files[ready.FileId] = new LargeFileStoredFacts
            {
                FileId = ready.FileId, SensorId = _sensor.Id, State = "packed", BuildState = "none", DownloadUrl = "/LargeFiles/Download/r/a",
                Application = "TTS", Host = "10.0.0.7",
            };
            _largeFiles.Files[waiting.FileId] = new LargeFileStoredFacts
            {
                FileId = waiting.FileId, SensorId = _sensor.Id, State = "verified", BuildState = "none", NotReadyReason = "no password",
            };
            _largeFiles.Files[routed.FileId] = new LargeFileStoredFacts
            {
                FileId = routed.FileId, SensorId = _sensor.Id, State = "verified", BuildState = "queued", IsSecure = false,
            };
            _largeFiles.Downloads[ready.FileId] = [new LargeFileDownloadFacts(DateTime.UtcNow, "viewer", "web")];

            var viewer = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor)));
            var manager = PageOf(await Controller(Manager()).GetRecentFilesView(Encode(_sensor)));

            FileValueRowViewModel Row(FileValuesPageViewModel page, LargeFileValue value) => page.Rows.Single(r => r.TimeTicks == value.Time.Ticks);

            var readyRow = Row(viewer, ready);
            Assert.Equal((LargeFileRowState.Ready, FileSensorPageService.SecureKind), (readyRow.LargeState, readyRow.Kind));
            Assert.Equal("/LargeFiles/Download/r/a", readyRow.DownloadUrl);
            Assert.Equal(("TTS", "10.0.0.7"), (readyRow.Application, readyRow.Host));
            Assert.Equal(ready.SourceModified, readyRow.SourceModified);
            Assert.False(readyRow.ShowsDownloads);
            Assert.True(Row(manager, ready).ShowsDownloads);
            Assert.Equal(ready.FileId, Row(manager, ready).FileId);

            var waitingRow = Row(viewer, waiting);
            Assert.Equal(LargeFileRowState.WaitingForPassword, waitingRow.LargeState);
            Assert.Null(waitingRow.DownloadUrl);
            Assert.Equal("no password", waitingRow.Reason);
            Assert.Equal((FileValueRowViewModel.Unknown, FileValueRowViewModel.Unknown), (waitingRow.Application, waitingRow.Host));

            var routedRow = Row(viewer, routed);
            Assert.Equal((LargeFileRowState.Packing, FileSensorPageService.NotSecureKind), (routedRow.LargeState, routedRow.Kind));

            var missingRow = Row(viewer, missing);
            Assert.Equal(LargeFileRowState.Missing, missingRow.LargeState);
            Assert.Null(missingRow.DownloadUrl);
            Assert.Equal(missing.FileId, Row(manager, missing).FileId);

            // The page lists a secure file without a password: the notice, with the settings for the Manager.
            Assert.True(viewer.ShowPasswordMissing);
            Assert.NotNull(manager.PasswordSettingsUrl);
        }

        [Fact]
        public async Task ARowWhoseFileIsAnotherSensors_ShowsNothingOfThatFile_AndAStoreFaultIsNotAMissingFile()
        {
            var foreign = AddLarge(_sensor, "foreign.dmp", 100);
            var unreadable = AddLarge(_sensor, "unreadable.dmp", 100);
            AddValues(_sensor, 1);

            _largeFiles.Files[foreign.FileId] = new LargeFileStoredFacts
            {
                FileId = foreign.FileId, SensorId = _hidden.Id, State = "packed", DownloadUrl = "/LargeFiles/Download/x/y", Application = "other",
            };
            _largeFiles.Files[unreadable.FileId] = new LargeFileStoredFacts { FileId = unreadable.FileId, State = LargeFileStoredFacts.Unavailable };

            var page = PageOf(await Controller(Manager()).GetRecentFilesView(Encode(_sensor)));

            var foreignRow = page.Rows.Single(r => r.TimeTicks == foreign.Time.Ticks);
            Assert.Equal(LargeFileRowState.Missing, foreignRow.LargeState);
            Assert.Null(foreignRow.DownloadUrl);
            Assert.Equal(FileValueRowViewModel.Unknown, foreignRow.Application);

            var unreadableRow = page.Rows.Single(r => r.TimeTicks == unreadable.Time.Ticks);
            Assert.Equal(LargeFileRowState.Unavailable, unreadableRow.LargeState);
            Assert.Null(unreadableRow.Kind);
            Assert.Null(unreadableRow.DownloadUrl);
        }

        // A routed SendFile above the frame quarter arrives as a not secure large value: whatever its extension and size,
        // no preview and no content download, only its archive.
        [Theory]
        [InlineData("notes.txt", 3L * 1024 * 1024)]
        [InlineData("small.txt", 100L * 1024)]
        [InlineData("table.csv", 2L * 1024 * 1024)]
        public async Task ALargeTextFile_HasNoPreview_OnlyItsArchive(string name, long size)
        {
            var routed = AddLarge(_sensor, name, size);
            AddValues(_sensor, 1);

            _largeFiles.Files[routed.FileId] = new LargeFileStoredFacts
            {
                FileId = routed.FileId, SensorId = _sensor.Id, State = "packed", IsSecure = false, DownloadUrl = "/LargeFiles/Download/f/a",
            };

            var row = PageOf(await Controller(Viewer()).GetRecentFilesView(Encode(_sensor))).Rows.Single(r => r.TimeTicks == routed.Time.Ticks);

            Assert.True(row.IsLarge);
            Assert.False(row.IsPreviewEnabled);
            Assert.Equal("/LargeFiles/Download/f/a", row.DownloadUrl);
            Assert.Equal(name, row.Name);

            // The ordinary actions never give it out, whatever its size.
            Assert.IsType<NotFoundResult>(await Controller(Viewer()).GetFileStream(Encode(_sensor), routed.Time.Ticks));
        }

        [Fact]
        public void TheDownloadsOfAFile_AreReadOnRequest_ForAManagerOrAnAdmin_OfThisSensorsFilesOnly()
        {
            var file = AddLarge(_sensor, "ready.dmp", 100);
            var other = AddLarge(_hidden, "other.dmp", 100);

            _largeFiles.Files[file.FileId] = new LargeFileStoredFacts { FileId = file.FileId, SensorId = _sensor.Id, State = "packed" };
            _largeFiles.Files[other.FileId] = new LargeFileStoredFacts { FileId = other.FileId, SensorId = _hidden.Id, State = "packed" };
            _largeFiles.Downloads[file.FileId] = Enumerable.Range(0, FileSensorPageService.MaxDownloadsShown + 5)
                .Select(i => new LargeFileDownloadFacts(Start.AddMinutes(-i), $"user{i}", "web")).ToList();

            var managed = Assert.IsType<PartialViewResult>(Controller(Manager()).GetLargeFileDownloads(Encode(_sensor), file.FileId));
            var model = Assert.IsType<LargeFileDownloadsViewModel>(managed.Model);

            Assert.Equal("_LargeFileDownloads", managed.ViewName);
            Assert.Equal(FileSensorPageService.MaxDownloadsShown, model.Downloads.Count);
            Assert.True(model.IsCut);
            Assert.IsType<PartialViewResult>(Controller(Admin()).GetLargeFileDownloads(Encode(_sensor), file.FileId));

            // A Viewer, a file of another sensor, an unknown file: the same answer.
            Assert.IsType<NotFoundResult>(Controller(Viewer()).GetLargeFileDownloads(Encode(_sensor), file.FileId));
            Assert.IsType<NotFoundResult>(Controller(Manager()).GetLargeFileDownloads(Encode(_sensor), other.FileId));
            Assert.IsType<NotFoundResult>(Controller(Manager()).GetLargeFileDownloads(Encode(_sensor), Guid.NewGuid()));
        }


        // The download names its file after the sensor's path; a path the plain filename cannot carry (Cyrillic, a percent
        // sign) travels in filename* (RFC 5987), which the page's download reads first.
        [Fact]
        public async Task TheDownload_CarriesANonAsciiPath_InFilenameStar()
        {
            var sensor = AddFileSensor(_product, "дамп%1");
            AddValues(sensor, 1);

            var result = Assert.IsType<FileContentResult>(await Controller(Viewer()).GetFile(Encode(sensor), 0));

            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
            Microsoft.Extensions.DependencyInjection.MvcCoreServiceCollectionExtensions.AddMvcCore(services);

            var http = new DefaultHttpContext
            {
                RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
            };
            http.Response.Body = new System.IO.MemoryStream();

            await result.ExecuteResultAsync(new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));

            var disposition = http.Response.Headers.ContentDisposition.ToString();
            var star = System.Text.RegularExpressions.Regex.Match(disposition, "filename\\*=UTF-8''([^;]+)");

            Assert.True(star.Success, disposition);
            Assert.Equal("дамп%1.txt", Uri.UnescapeDataString(star.Groups[1].Value));
        }

        private static FileValuesPageViewModel PageOf(IActionResult result) =>
            Assert.IsType<FileValuesPageViewModel>(Assert.IsType<PartialViewResult>(result).Model);

        private void AddValues(BaseSensorModel sensor, int count, string extension = "txt", long size = 10)
        {
            var rows = _rows[sensor.Id];

            for (var i = 0; i < count; i++)
            {
                var value = new FileValue
                {
                    Time = Start.AddMinutes(rows.Count),
                    ReceivingTime = Start.AddMinutes(rows.Count),
                    Name = $"file{rows.Count}",
                    Extension = extension,
                    OriginalSize = size,
                    Value = Content(rows.Count, size),
                    Status = SensorStatus.Ok,
                };

                rows.Add(value);
                sensor.TryAddValue(value);
            }
        }

        // A large value, newer than every value the sensor holds.
        private LargeFileValue AddLarge(BaseSensorModel sensor, string name, long size)
        {
            var rows = _rows[sensor.Id];
            var value = new LargeFileValue
            {
                Time = Start.AddMinutes(rows.Count),
                ReceivingTime = Start.AddMinutes(rows.Count),
                Name = HSMServer.Core.Extensions.FileValueNameExtensions.StemOf(name, System.IO.Path.GetExtension(name).TrimStart('.')),
                Extension = System.IO.Path.GetExtension(name).TrimStart('.'),
                OriginalSize = size,
                Value = [],
                Status = SensorStatus.Ok,
                FileId = Guid.NewGuid(),
                Hash = new byte[32],
                SourceModified = Start.AddDays(-1),
            };

            rows.Add(value);
            sensor.TryAddValue(value);

            return value;
        }

        // Uncompressed content of the announced size (a value whose content is as long as its size is not inflated).
        private static byte[] Content(int index, long size)
        {
            var content = new byte[size];
            content[0] = (byte)index;
            return content;
        }

        private static async IAsyncEnumerable<List<BaseValue>> Empty()
        {
            await Task.CompletedTask;
            yield return [];
        }

        // The sensor-values database as the cache reads it: from..to inclusive, newest first, at most |count|.
        private async IAsyncEnumerable<List<BaseValue>> ReadRows(Guid id, DateTime from, DateTime to, int count)
        {
            await Task.CompletedTask;

            var rows = _rows.TryGetValue(id, out var list) ? list : [];

            yield return rows.Where(v => v.Time >= from && v.Time <= to)
                             .OrderByDescending(v => v.Time)
                             .Take(Math.Abs(count))
                             .Cast<BaseValue>()
                             .ToList();
        }

        private User Viewer()
        {
            var user = new User("viewer");
            user.ProductsRoles.Add((_product.Id, ProductRoleEnum.ProductViewer));
            return user;
        }

        private static User Admin() => new("admin") { IsAdmin = true };

        private User Manager()
        {
            var user = new User("manager");
            user.ProductsRoles.Add((_product.Id, ProductRoleEnum.ProductManager));
            return user;
        }

        private HomeController Controller(User user)
        {
            var recorder = new HSMServer.Model.ManagementApi.ChangeSets.ChangeSetRecorder(
                ChangeSetTestHelpers.Journal(),
                ChangeSetTestHelpers.JournalService(),
                CommonMoqs.CreateNullLogger<HSMServer.Model.ManagementApi.ChangeSets.ChangeSetRecorder>());

            var policyWriter = new HSMServer.Model.ManagementApi.Alerts.PolicyAdministrationService(
                _cache.Object, _tokenAuthorization.Object, _users.Object, _chats.Object,
                _folders.Object, _schedules.Object, recorder);

            return new HomeController(_cache.Object, _folders.Object,
                new UserTreeAccess(new TreeViewModel(_cache.Object, _folders.Object, _users.Object), _folders.Object),
                _users.Object, new Mock<IJournalService>().Object, _chats.Object, new Mock<IDatabaseCore>().Object,
                _schedules.Object, policyWriter,
                new SensorMoveAdministrationService(_cache.Object, _tokenAuthorization.Object, _users.Object),
                new FileSensorPageService(_cache.Object, _largeFiles))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
            };
        }

        private BaseSensorModel AddFileSensor(ProductModel product, string name)
        {
            var sensor = SensorModelFactory.Build(
                EntitiesFactory.BuildSensorEntity(name: name, type: (byte)SensorType.File) with { Id = Guid.NewGuid().ToString() });

            product.AddSensor(sensor);
            _cache.Setup(c => c.GetSensor(sensor.Id)).Returns(sensor);
            _rows[sensor.Id] = [];

            return sensor;
        }

        private static string Encode(BaseSensorModel sensor) => SensorPathHelper.EncodeGuid(sensor.Id);


        private sealed class FakeLargeFiles : ILargeFilePageSource
        {
            public Dictionary<Guid, List<LargeFileUploadFacts>> Uploads { get; } = [];

            public Dictionary<Guid, LargeFileStoredFacts> Files { get; } = [];

            public Dictionary<Guid, List<LargeFileDownloadFacts>> Downloads { get; } = [];

            public bool HasPassword { get; set; } = true;

            public Exception DownloadsFault { get; set; }


            public IReadOnlyList<LargeFileUploadFacts> GetUploads(Guid sensorId) => Uploads.TryGetValue(sensorId, out var list) ? list : [];

            public LargeFileStoredFacts Describe(Guid fileId) => Files.GetValueOrDefault(fileId);

            public bool HasDumpPassword(Guid productId) => HasPassword;

            public IReadOnlyList<LargeFileDownloadFacts> GetDownloads(Guid productId, Guid fileId, int limit) =>
                DownloadsFault is { } fault ? throw fault : Downloads.TryGetValue(fileId, out var list) ? list.Take(limit).ToList() : [];
        }
    }
}
