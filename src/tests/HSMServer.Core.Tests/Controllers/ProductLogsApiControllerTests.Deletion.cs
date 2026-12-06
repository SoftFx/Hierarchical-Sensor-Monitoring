using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.LogStore;
using HSMServer.Mcp;
using HSMServer.Model.Authentication;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ProductLogs;
using ModelContextProtocol;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // Deletion by filter (#2043, step 8.7, D4): the names a request resolves to, the two steps over REST and the cookie seam,
    // the journal, the list and the stop, and the MCP preview without a token.
    public sealed partial class ProductLogsApiControllerTests
    {
        private const string DeletionStoresOwnWords = "cannot parse filter: password=hunter2 near 'a stored line'";


        // === The names of a request ===

        [Fact]
        public async Task AProductsDeletion_DeletesItsOwnNamesEachInItsTenant_AndTheRunIsJournaledWithoutALine()
        {
            var product = await AddProductAsync();
            var legacy = $"legacy_{Guid.NewGuid():N}";
            Assert.Equal(200, StatusOf(Controller().AddLogName(product.Id, new AddLogNameRequestDto { Name = legacy, Tenant = "7:0" })));
            _records.Clear();

            var (options, reader, deleter) = DeletionStore();
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var request = new LogDeletionRequestDto { ProductId = product.Id, StorageClass = "short", Extra = "level:debug" };

            var preview = Assert.IsType<LogDeletionPreviewDto>(BodyOf(await Controller(storeOptions: options, deletions: deletions).PreviewLogDeletion(request, default)));

            Assert.Equal(["0:0", "7:0"], preview.Tasks.Select(t => t.Tenant));
            Assert.Contains($"\"{product.DisplayName}\"", preview.Tasks[0].Filter);
            Assert.DoesNotContain(legacy, preview.Tasks[0].Filter);
            Assert.Contains($"\"{legacy}\"", preview.Tasks[1].Filter);
            Assert.All(preview.Tasks, t => Assert.EndsWith("AND (level:debug)", t.Filter));
            Assert.Equal(84, preview.Lines);
            Assert.False(string.IsNullOrEmpty(preview.ConfirmationToken));
            Assert.Empty(deleter.Started);
            Assert.Empty(_records);

            var run = await Controller(storeOptions: options, deletions: deletions).RunLogDeletion(new RunLogDeletionRequestDto
            {
                ProductId = product.Id,
                StorageClass = "short",
                Extra = "level:debug",
                From = preview.From,
                To = preview.To,
                ConfirmationToken = preview.ConfirmationToken,
            }, default);

            Assert.Equal(200, StatusOf(run));
            var started = Assert.IsType<LogDeletionRunDto>(BodyOf(run));
            Assert.Equal(preview.Tasks.Select(t => t.Filter), deleter.Started.Select(s => s.Filter));
            Assert.All(started.Tasks, t => Assert.Equal("ok", t.Status));

            Assert.Equal(2, _records.Count);
            Assert.All(_records, r =>
            {
                Assert.Equal(ProductLogsService.LogDeletionJournalProperty, r.PropertyName);
                Assert.Equal(InitiatorInfo.AsUser("admin").ToString(), r.Initiator);
                Assert.Equal(product.Id.ToString(), r.ProductId);
                Assert.Contains("42 line(s) counted at the preview; filter {", r.NewValue);
                Assert.DoesNotContain("gateway", r.NewValue); // a group's name is what the store read: not journaled
            });
            Assert.Contains(_records, r => r.NewValue.StartsWith("class short tenant 0:0: task "));
        }

        [Fact]
        public async Task AStoreName_IsDeletedInItsTenant_OrInEveryTenant()
        {
            var (options, reader, deleter) = DeletionStore();
            var deletions = new LogStoreDeletions(options, reader, deleter);

            var one = Assert.IsType<LogDeletionPreviewDto>(BodyOf(await Controller(storeOptions: options, deletions: deletions)
                .PreviewLogDeletion(new LogDeletionRequestDto { Name = "gone", Tenant = "7:0", StorageClass = "long" }, default)));
            Assert.Equal(["long 7:0"], one.Tasks.Select(t => $"{t.StorageClass} {t.Tenant}"));

            var every = Assert.IsType<LogDeletionPreviewDto>(BodyOf(await Controller(storeOptions: options, deletions: deletions)
                .PreviewLogDeletion(new LogDeletionRequestDto { Name = "gone" }, default)));
            Assert.Equal(["short 0:0", "short 7:0", "long 0:0", "long 7:0"], every.Tasks.Select(t => $"{t.StorageClass} {t.Tenant}").OrderByDescending(t => t.StartsWith("short")));
            Assert.All(every.Tasks, t => Assert.StartsWith("{product in (\"gone\")}", t.Filter));
        }

        [Fact]
        public async Task ARequestWithoutAProductOrAName_OrWithBoth_OrOfAnUnknownProduct_IsRefused_AndNothingIsCounted()
        {
            var product = await AddProductAsync();
            var (options, reader, deleter) = DeletionStore();
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var controller = Controller(storeOptions: options, deletions: deletions);

            var none = await controller.PreviewLogDeletion(new LogDeletionRequestDto { StorageClass = "short" }, default);
            Assert.Equal(422, StatusOf(none));
            Assert.Equal(["name"], ErrorOf(none).Details.Keys);

            Assert.Equal(422, StatusOf(await controller.PreviewLogDeletion(null, default)));
            Assert.Equal(422, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { ProductId = product.Id, Name = "x" }, default)));
            Assert.Equal(422, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { ProductId = product.Id, Tenant = "0:0" }, default)));
            Assert.Equal(422, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { Name = "x", Tenant = "zero" }, default)));
            Assert.Equal(404, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { ProductId = Guid.NewGuid() }, default)));
            Assert.Equal(422, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { Name = "x", Extra = "a | delete" }, default)));
            Assert.Equal(404, StatusOf(await controller.RunLogDeletion(new RunLogDeletionRequestDto { ProductId = Guid.NewGuid(), ConfirmationToken = "v1.x" }, default)));

            Assert.Empty(reader.Calls);
            Assert.Empty(deleter.Started);
            Assert.Empty(_records);
        }


        // === The token binds the user, not the credential ===

        [Fact]
        public async Task ATokenPreviewedByOneUser_IsRefusedToAnother_AndTakenFromTheSameUserOverTheOtherRoute()
        {
            var (options, reader, deleter) = DeletionStore();
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var service = Service(storeOptions: options, deletions: deletions);
            var request = new LogDeletionRequestDto { Name = "gone", Tenant = "0:0", StorageClass = "short" };

            // The owner of the API token in the cookie: the same user.
            var owner = new User("admin") { Id = OwnerId, IsAdmin = true };
            var other = new User("other-admin") { Id = Guid.NewGuid(), IsAdmin = true };

            var preview = (await service.PreviewLogDeletionAsync(request, owner, default, new CookieAdminAccess(owner))).Value;
            RunLogDeletionRequestDto Run() => new()
            {
                Name = "gone", Tenant = "0:0", StorageClass = "short", From = preview.From, To = preview.To, ConfirmationToken = preview.ConfirmationToken,
            };

            var refused = (await service.RunLogDeletionAsync(Run(), other, default, new CookieAdminAccess(other))).ToActionResult();
            Assert.Equal(422, StatusOf(refused));
            Assert.Equal(["confirmationToken"], ErrorOf(refused).Details.Keys);
            Assert.Empty(deleter.Started);
            Assert.Empty(_records);

            // The refused attempt did not spend it: its user runs it with the bearer token.
            Assert.Equal(200, StatusOf(await Controller(storeOptions: options, deletions: deletions).RunLogDeletion(Run(), default)));
            Assert.Single(deleter.Started);

            // Once.
            Assert.Equal(422, StatusOf(await Controller(storeOptions: options, deletions: deletions).RunLogDeletion(Run(), default)));
            Assert.Single(deleter.Started);
        }


        // === What the store says stays out ===

        [Fact]
        public async Task TheStoresOwnWords_AreNotInTheAnswers_NorInTheJournal()
        {
            var options = LogStoreDeletionsTests.Bundled();
            var reader = new LogStoreDeletionsTests.Reader
            {
                Answer = t => t.AccountId == 7 ? LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Refused, DeletionStoresOwnWords) : null,
            };
            var deleter = new LogStoreDeletionsTests.Deleter
            {
                StartAnswer = _ => LogStoreResult<string>.Fail(LogStoreCallStatus.Refused, DeletionStoresOwnWords),
            };
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var controller = Controller(storeOptions: options, deletions: deletions);

            // A class the store did not count: no token, the status only.
            var partial = Assert.IsType<LogDeletionPreviewDto>(BodyOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { Name = "gone", StorageClass = "short" }, default)));
            Assert.Null(partial.ConfirmationToken);
            Assert.Equal(["ok", "refused"], partial.Tasks.Select(t => t.Status));
            Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(partial));

            // A run the store refused to start: 409 naming the status, journaled with the status.
            var request = new LogDeletionRequestDto { Name = "gone", Tenant = "0:0", StorageClass = "short" };
            var preview = Assert.IsType<LogDeletionPreviewDto>(BodyOf(await controller.PreviewLogDeletion(request, default)));
            var run = await controller.RunLogDeletion(new RunLogDeletionRequestDto
            {
                Name = "gone", Tenant = "0:0", StorageClass = "short", From = preview.From, To = preview.To, ConfirmationToken = preview.ConfirmationToken,
            }, default);

            Assert.Equal(409, StatusOf(run));
            Assert.DoesNotContain("hunter2", JsonSerializer.Serialize(ErrorOf(run)));
            Assert.Contains("Refused", ErrorOf(run).Message);

            var record = Assert.Single(_records);
            Assert.Contains("not started (Refused)", record.NewValue);
            Assert.DoesNotContain("hunter2", record.NewValue);
            Assert.Equal("product logs", record.Path);
        }


        // === Without a delete login, or without a store ===

        [Fact]
        public async Task AnExistingStoreWithoutADeleteLogin_SaysSo_AndRefusesThePreview()
        {
            var options = LogStoreDeletionsTests.Existing(withDeleteLogin: false);
            var reader = new LogStoreDeletionsTests.Reader();
            var deleter = new LogStoreDeletionsTests.Deleter();
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var controller = Controller(storeOptions: options, deletions: deletions);

            Assert.Equal(409, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { Name = "gone" }, default)));

            var list = Assert.IsType<LogDeletionsDto>(BodyOf(await controller.GetLogDeletions(default)));
            Assert.All(list.Classes, c => Assert.False(c.DeletionAvailable));
            Assert.Empty(deleter.Listed);

            var store = Assert.IsType<LogStoreDto>(BodyOf(await Controller(storeOptions: options).GetLogStore()));
            Assert.All(store.Classes, c => Assert.False(c.DeletionAvailable));
            Assert.All(store.Classes.SelectMany(c => c.Tenants), t => Assert.False(t.DeletionAvailable));

            Assert.Empty(reader.Calls);
            Assert.Empty(_records);
        }

        [Fact]
        public async Task TheBundledStore_CanDelete()
        {
            var options = LogStoreDeletionsTests.Bundled();
            var store = Assert.IsType<LogStoreDto>(BodyOf(await Controller(storeOptions: options).GetLogStore()));

            Assert.All(store.Classes, c => Assert.True(c.DeletionAvailable));
        }

        [Fact]
        public async Task AnExistingStoreWithADeleteLogin_CanDelete_WithoutShowingTheLogin()
        {
            var options = LogStoreDeletionsTests.Existing(withDeleteLogin: true);
            var deleter = new LogStoreDeletionsTests.Deleter();
            var deletions = new LogStoreDeletions(options, new LogStoreDeletionsTests.Reader(), deleter);

            var store = Assert.IsType<LogStoreDto>(BodyOf(await Controller(storeOptions: options).GetLogStore()));
            Assert.All(store.Classes, c => Assert.True(c.DeletionAvailable));
            AssertNoAddressLoginOrSecret(store, options);

            var list = await Controller(storeOptions: options, deletions: deletions).GetLogDeletions(default);
            Assert.All(Assert.IsType<LogDeletionsDto>(BodyOf(list)).Classes, c => Assert.True(c.DeletionAvailable));
            Assert.DoesNotContain("deleter-", JsonSerializer.Serialize(BodyOf(list)));
            Assert.NotEmpty(deleter.Listed);
        }

        [Fact]
        public async Task WithoutAStore_ThePreviewIsAConflict_AndTheListIsEmpty()
        {
            var controller = Controller();

            Assert.Equal(409, StatusOf(await controller.PreviewLogDeletion(new LogDeletionRequestDto { Name = "gone" }, default)));
            Assert.Equal(404, StatusOf(await controller.StopLogDeletion("1", "short", default)));

            var list = Assert.IsType<LogDeletionsDto>(BodyOf(await controller.GetLogDeletions(default)));
            Assert.Equal("off", list.Mode);
            Assert.Empty(list.Classes);
        }


        // === The list and the stop ===

        [Fact]
        public async Task TheList_ShowsTheRunningTasksAndTheRecentRuns_AndAStopOfAnotherTenantsTaskIsNotFound()
        {
            var options = LogStoreDeletionsTests.Bundled();
            var reader = new LogStoreDeletionsTests.Reader();
            var deleter = new LogStoreDeletionsTests.Deleter
            {
                Tasks =
                [
                    new LogStoreDeleteTask("5", [new LogTenant(0, 0)], "{product in (\"gone\")}", DateTime.UtcNow),
                    new LogStoreDeleteTask("6", [new LogTenant(9, 9)], "{product in (\"foreign\")}", DateTime.UtcNow),
                ],
            };
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var controller = Controller(storeOptions: options, deletions: deletions);

            var list = Assert.IsType<LogDeletionsDto>(BodyOf(await controller.GetLogDeletions(default)));
            Assert.Equal(["5"], list.Classes.Single(c => c.StorageClass == "short").Running.Select(t => t.TaskId));
            Assert.Empty(_records);

            Assert.Equal(404, StatusOf(await controller.StopLogDeletion("6", "short", default)));
            Assert.Equal(404, StatusOf(await controller.StopLogDeletion("7", "short", default)));
            Assert.Equal(404, StatusOf(await controller.StopLogDeletion("5", "nope", default)));
            Assert.Empty(deleter.Stopped);
            Assert.Empty(_records);

            Assert.Equal(200, StatusOf(await controller.StopLogDeletion("5", "short", default)));
            Assert.Equal(("0:0", "5"), (deleter.Stopped.Single().Target.Tenant, deleter.Stopped.Single().TaskId));

            var record = Assert.Single(_records);
            Assert.Equal(ProductLogsService.LogDeletionStopJournalProperty, record.PropertyName);
            Assert.Equal("class short tenant 0:0: task 5; filter {product in (\"gone\")}", record.NewValue);
        }


        // === MCP: the preview only, without a token ===

        [Fact]
        public async Task TheMcpPreview_GivesTheCountsWithoutAToken_ForAdministratorsOnly()
        {
            var (options, reader, deleter) = DeletionStore();
            var deletions = new LogStoreDeletions(options, reader, deleter);
            var tools = new ProductLogsMcpTools(Service(storeOptions: options, deletions: deletions), HttpOf(_caller));

            var preview = await tools.PreviewLogDeletion(name: "gone", tenant: "0:0", storageClass: "short");

            Assert.Equal(42, preview.Lines);
            Assert.Null(preview.ConfirmationToken);
            Assert.Null(preview.ExpiresAt);

            await Assert.ThrowsAsync<McpException>(() => tools.PreviewLogDeletion());

            Admit(read: true, write: false);
            var asked = reader.Calls.Count;
            await Assert.ThrowsAsync<McpException>(() => tools.PreviewLogDeletion(name: "gone"));
            Assert.Equal(asked, reader.Calls.Count);

            Assert.DoesNotContain(typeof(ProductLogsMcpTools).GetMethods(), m => m.Name.Contains("RunLogDeletion") || m.Name.Contains("StopLogDeletion"));
            Assert.Empty(deleter.Started);
            Assert.Empty(_records);
        }


        private static (LogStoreOptions Options, LogStoreDeletionsTests.Reader Reader, LogStoreDeletionsTests.Deleter Deleter) DeletionStore() =>
            (LogStoreDeletionsTests.Bundled(), new LogStoreDeletionsTests.Reader(), new LogStoreDeletionsTests.Deleter());
    }
}
