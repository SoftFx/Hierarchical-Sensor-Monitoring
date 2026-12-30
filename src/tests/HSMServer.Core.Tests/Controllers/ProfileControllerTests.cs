using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Model.Authentication;
using HSMServer.Model.Profile;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // Cookie-only token-management endpoints of the profile page (#1356 step 4,
    // simplified by #1384, named by #2246): the degraded-mode gates (kill switch,
    // unhealthy generations, quota), the create validation matrix (the permanent
    // name and the optional note), the name-uniqueness answer, the note editor,
    // the one-time secret contract, and the indistinguishable not-found answer for
    // foreign/dead entity ids.
    public class ProfileControllerTests
    {
        private static readonly Guid OwnerId = Guid.NewGuid();
        private static readonly Guid ForeignOwnerId = Guid.NewGuid();
        private static readonly Guid EntityId = Guid.NewGuid();

        private readonly Mock<IApiTokenManager> _tokens = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly ApiTokensConfig _config = new() { Enabled = true };

        private readonly User _user = new("owner") { Id = OwnerId };

        // Captured out-arguments of the manager lifecycle calls.
        private ApiTokenInfo _createdInfo;
        private string _createdToken;


        public ProfileControllerTests()
        {
            _users.Setup(u => u[OwnerId]).Returns(_user);
            _tokens.Setup(t => t.GetTokensByOwner(OwnerId)).Returns(new List<ApiTokenInfo>());

            _tokens.Setup(t => t.IsGenerationStateHealthy).Returns(true);
            _tokens.Setup(t => t.CountQuotaEligibleTokens(OwnerId)).Returns(0);

            _tokens.Setup(t => t.TryCreateToken(OwnerId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
                    out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny))
                .Callback(new CreateTokenCallback((Guid _, string __, string ___, bool ____, string _____,
                    out ApiTokenInfo info, out string token) =>
                {
                    info = BuildInfo();
                    token = "hsm_pat_v1_fulltoken";
                    _createdInfo = info;
                    _createdToken = token;
                }))
                .Returns(true);
        }


        private ProfileController CreateController(User signedInAs = null) =>
            new(_users.Object, _tokens.Object, _config, _cache.Object)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = signedInAs ?? _user },
                },
            };


        // ---- create -------------------------------------------------------------

        [Fact]
        public void CreateToken_Valid_ReturnsSecretExactlyOnce()
        {
            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.True(answer.Ok);
            Assert.Equal("hsm_pat_v1_fulltoken", answer.Token);
            Assert.Equal(EntityId, answer.EntityId);
        }


        // The name, the note and the flag reach the manager as three separate
        // inputs: the name is the permanent tree key, the note is what "Edit
        // note" edits later — dropping either, or swapping one for the other,
        // would silently change what the tree shows or what the editor saves.
        [Fact]
        public void CreateToken_NameNoteAndReadOnlyFlag_ReachTheManagerUntouched()
        {
            string receivedName = null, receivedNote = null;
            bool? receivedReadOnly = null;

            SetupCreate((Guid _, string name, string note, bool readOnly, string ___,
                out ApiTokenInfo info, out string token) =>
            {
                receivedName = name;
                receivedNote = note;
                receivedReadOnly = readOnly;
                info = BuildInfo();
                token = "hsm_pat_v1_fulltoken";
            });

            var request = BuildCreateRequest();
            request.Name = "  ci\r\nrunner  ";
            request.Note = "  Grafana\tdashboard  ";
            request.ReadOnly = true;

            var answer = Mutate(CreateController().CreateToken(request));

            Assert.True(answer.Ok);
            Assert.Equal("ci  runner", receivedName);       // control characters become spaces, trimmed
            Assert.Equal("Grafana dashboard", receivedNote);
            Assert.True(receivedReadOnly);
        }


        // The note is optional: absent or blank reaches the manager as blank
        // (its single persisted shape for "none" is null). No default is
        // generated any more — the NAME identifies the token.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void CreateToken_BlankNote_IsPassedThroughBlank_NoDefaultGenerated(string note)
        {
            var request = BuildCreateRequest();
            request.Note = note;

            Assert.Equal(string.Empty, CreateCapturing(request).note);
        }


        [Fact]
        public void CreateToken_ReadOnlyFlag_PassedToManagerUntouched()
        {
            // The flag is the token's whole power profile and is fixed at creation;
            // the surface must neither drop it (a read-write mint from a read-only
            // request) nor flip it.
            var request = BuildCreateRequest();
            request.ReadOnly = true;

            Assert.True(CreateCapturing(request).readOnly);
        }


        [Fact]
        public void CreateToken_Disabled_DeniedWithoutManagerCall()
        {
            _config.Enabled = false;

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("disabled", answer.Error);
            _tokens.Verify(t => t.TryCreateToken(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string>(), out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny), Times.Never);
        }


        [Fact]
        public void CreateToken_UnhealthyGenerations_Denied()
        {
            _tokens.Setup(t => t.IsGenerationStateHealthy).Returns(false);

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("unhealthy", answer.Error);
        }


        [Fact]
        public void CreateToken_AtQuota_Denied()
        {
            _config.MaxTokensPerUser = 10;
            _tokens.Setup(t => t.CountQuotaEligibleTokens(OwnerId)).Returns(10);

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("quota", answer.Error);
            VerifyNoCreate();
        }


        // The name is required and must be a safe tree-path segment: blank,
        // control-only, over-long, containing '/', '\' or a tab, or starting with a dot.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\u0001\u0002")]
        [InlineData("ci/deploy")]
        [InlineData("CORP\\svc-grafana")]
        [InlineData(".hidden")]
        [InlineData(".")]
        [InlineData("..")]
        public void CreateToken_InvalidName_DeniedWithoutManagerCall(string name)
        {
            var request = BuildCreateRequest();
            request.Name = name;

            var answer = Mutate(CreateController().CreateToken(request));

            Assert.False(answer.Ok);
            Assert.Equal("invalid_name", answer.Error);
            VerifyNoCreate();
        }


        [Fact]
        public void CreateToken_NameOverHundredCharacters_Denied_HundredPass()
        {
            var request = BuildCreateRequest();
            request.Name = new string('n', ApiTokenNameRules.MaxNameLength + 1);

            var answer = Mutate(CreateController().CreateToken(request));

            Assert.False(answer.Ok);
            Assert.Equal("invalid_name", answer.Error);
            VerifyNoCreate();

            request.Name = new string('n', ApiTokenNameRules.MaxNameLength);
            Assert.True(Mutate(CreateController().CreateToken(request)).Ok);
        }


        [Fact]
        public void CreateToken_NoteOverTwoHundredCharacters_Denied()
        {
            var request = BuildCreateRequest();
            request.Note = new string('n', ApiTokenNameRules.MaxNoteLength + 1);

            var answer = Mutate(CreateController().CreateToken(request));

            Assert.False(answer.Ok);
            Assert.Equal("invalid_request", answer.Error);
            VerifyNoCreate();
        }


        // A name held by another LIVE token of the same owner is refused with its
        // own code the page can word; the surface asks with the model's comparison
        // (names that differ only in case are one name), through the manager's
        // narrow rule.
        [Fact]
        public void CreateToken_NameTakenByAnotherLiveToken_DeniedAsDuplicate()
        {
            _tokens.Setup(t => t.HasLiveTokenNamed(OwnerId, "ci runner", It.IsAny<StringComparison>())).Returns(true);

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("duplicate_name", answer.Error);
            Assert.Contains("ci runner", answer.Message);
            VerifyNoCreate();
            _tokens.Verify(t => t.HasLiveTokenNamed(OwnerId, "ci runner", ApiTokenNameRules.NameComparison), Times.Once);
        }

        [Fact]
        public void CreateToken_NameInAnotherCase_IsStillATakenName()
        {
            // "CI Runner" is "ci runner" to the model: the surface asks the
            // manager with the model's comparison, so the answer is the
            // duplicate one whatever the case the owner typed.
            _tokens.Setup(t => t.HasLiveTokenNamed(OwnerId, "CI RUNNER", StringComparison.OrdinalIgnoreCase)).Returns(true);

            var request = BuildCreateRequest();
            request.Name = "CI RUNNER";

            Assert.Equal("duplicate_name", Mutate(CreateController().CreateToken(request)).Error);
            VerifyNoCreate();
        }


        // The pre-check is friendly only; the hard bound is the manager's inside
        // its serialized create path. When a concurrent create takes the name
        // between the pre-check and the manager call, the loser must still be
        // told "duplicate name" — not sent to read the server log.
        [Fact]
        public void CreateToken_NameTakenBetweenPreCheckAndManager_StillAnsweredAsDuplicate()
        {
            _tokens.SetupSequence(t => t.HasLiveTokenNamed(OwnerId, "ci runner", It.IsAny<StringComparison>()))
                .Returns(false)
                .Returns(true);
            SetupCreate((Guid _, string __, string ___, bool ____, string _____, out ApiTokenInfo info, out string token) =>
            {
                info = null;
                token = null;
            }, returns: false);

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("duplicate_name", answer.Error);
        }


        [Fact]
        public void CreateToken_QuotaReachedBetweenPreCheckAndManager_StillAnsweredAsQuota()
        {
            _config.MaxTokensPerUser = 10;
            _tokens.SetupSequence(t => t.CountQuotaEligibleTokens(OwnerId))
                .Returns(0)
                .Returns(10);
            SetupCreate((Guid _, string __, string ___, bool ____, string _____, out ApiTokenInfo info, out string token) =>
            {
                info = null;
                token = null;
            }, returns: false);

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("quota", answer.Error);
        }


        [Fact]
        public void CreateToken_ManagerFailure_Reported()
        {
            SetupCreate((Guid _, string __, string ___, bool ____, string _____, out ApiTokenInfo info, out string token) =>
            {
                info = null;
                token = null;
            }, returns: false);

            var answer = Mutate(CreateController().CreateToken(BuildCreateRequest()));

            Assert.False(answer.Ok);
            Assert.Equal("create_failed", answer.Error);
        }


        // ---- note editor -------------------------------------------------------

        [Fact]
        public void UpdateNote_Valid_CallsManagerWithTheNote()
        {
            string persisted = null;
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());
            SetupUpdateNote((Guid _, string note, out ApiTokenInfo info) =>
            {
                persisted = note;
                info = null;
            });

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest
            {
                EntityId = EntityId,
                Note = "  rotated every week\r\nby ci  ",
            }));

            Assert.True(answer.Ok);
            Assert.Equal("rotated every week  by ci", persisted);
        }


        // The note is the only mutable field: a blank one clears it, which is a
        // valid edit — not the invalid_name the old rename endpoint answered.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void UpdateNote_BlankNote_ClearsIt(string note)
        {
            string persisted = null;
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());
            SetupUpdateNote((Guid _, string value, out ApiTokenInfo info) =>
            {
                persisted = value;
                info = null;
            });

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = note }));

            Assert.True(answer.Ok);
            Assert.Equal(string.Empty, persisted);
        }


        [Fact]
        public void UpdateNote_TooLong_DeniedWithoutManagerCall()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest
            {
                EntityId = EntityId,
                Note = new string('n', ApiTokenNameRules.MaxNoteLength + 1),
            }));

            Assert.False(answer.Ok);
            Assert.Equal("invalid_request", answer.Error);
            _tokens.Verify(t => t.TryUpdateNote(It.IsAny<Guid>(), It.IsAny<string>(), out It.Ref<ApiTokenInfo>.IsAny), Times.Never);
        }


        [Fact]
        public void UpdateNote_ManagerFailure_Reported()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());
            SetupUpdateNote((Guid _, string __, out ApiTokenInfo info) => info = null, returns: false);

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = "note" }));

            Assert.False(answer.Ok);
            Assert.Equal("note_failed", answer.Error);
        }


        [Fact]
        public void UpdateNote_ForeignToken_IndistinguishableNotFound()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo(ForeignOwnerId));

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = "note" }));

            Assert.False(answer.Ok);
            Assert.Equal("not_found", answer.Error);
            _tokens.Verify(t => t.TryUpdateNote(It.IsAny<Guid>(), It.IsAny<string>(), out It.Ref<ApiTokenInfo>.IsAny), Times.Never);
        }


        [Fact]
        public void UpdateNote_RevokedToken_NotFound()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId))
                .Returns(BuildInfo() with { RevokedAtUtc = DateTime.UtcNow.Ticks });

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = "note" }));

            Assert.False(answer.Ok);
            Assert.Equal("not_found", answer.Error);
        }


        [Fact]
        public void UpdateNote_Disabled_Denied()
        {
            _config.Enabled = false;
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = "note" }));

            Assert.Equal("disabled", answer.Error);
        }


        [Fact]
        public void UpdateNote_UnhealthyGenerations_Denied()
        {
            _tokens.Setup(t => t.IsGenerationStateHealthy).Returns(false);
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = "note" }));

            Assert.Equal("unhealthy", answer.Error);
        }


        [Fact]
        public void UpdateNote_GenerationInvalidatedToken_NotFound()
        {
            // The liveness rule must match what the page renders: a row the list shows
            // as "invalidated" (dead, no buttons) answers not_found here too, instead
            // of failing inside the manager with a misleading note_failed.
            _tokens.Setup(t => t.GlobalRevocationGeneration).Returns(5);
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId))
                .Returns(BuildInfo() with { GlobalRevocationGenerationAtIssue = 4 });

            var answer = Mutate(CreateController().UpdateNote(new UpdateNoteRequest { EntityId = EntityId, Note = "note" }));

            Assert.False(answer.Ok);
            Assert.Equal("not_found", answer.Error);
            _tokens.Verify(t => t.TryUpdateNote(It.IsAny<Guid>(), It.IsAny<string>(), out It.Ref<ApiTokenInfo>.IsAny), Times.Never);
        }


        // ---- rotate / revoke ------------------------------------------------------

        [Fact]
        public void RotateToken_Valid_ReturnsNewSecretOnce()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());
            _tokens.Setup(t => t.TryRotateToken(EntityId, It.IsAny<string>(),
                    out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny))
                .Callback(new RotateCallback((Guid _, string ___, out ApiTokenInfo ____, out string token) =>
                {
                    ____ = null;
                    token = "hsm_pat_v1_rotated";
                }))
                .Returns(true);

            var answer = Mutate(CreateController().RotateToken(new RotateTokenRequest { EntityId = EntityId }));

            Assert.True(answer.Ok);
            Assert.Equal("hsm_pat_v1_rotated", answer.Token);
        }


        [Fact]
        public void RotateToken_ForeignToken_NotFound()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo(ForeignOwnerId));

            var answer = Mutate(CreateController().RotateToken(new RotateTokenRequest { EntityId = EntityId }));

            Assert.Equal("not_found", answer.Error);
        }


        [Fact]
        public void RotateToken_RevokedToken_NotFound()
        {
            // Rotation is the one lifecycle op that mints a fresh live credential — its
            // guards are worth pinning at the controller level, symmetric with create.
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId))
                .Returns(BuildInfo() with { RevokedAtUtc = DateTime.UtcNow.Ticks });

            var answer = Mutate(CreateController().RotateToken(new RotateTokenRequest { EntityId = EntityId }));

            Assert.Equal("not_found", answer.Error);
            _tokens.Verify(t => t.TryRotateToken(It.IsAny<Guid>(), It.IsAny<string>(),
                out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny), Times.Never);
        }


        [Fact]
        public void RotateToken_Disabled_Denied()
        {
            _config.Enabled = false;
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());

            var answer = Mutate(CreateController().RotateToken(new RotateTokenRequest { EntityId = EntityId }));

            Assert.Equal("disabled", answer.Error);
            _tokens.Verify(t => t.TryRotateToken(It.IsAny<Guid>(), It.IsAny<string>(),
                out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny), Times.Never);
        }


        [Fact]
        public void RotateToken_UnhealthyGenerations_Denied()
        {
            _tokens.Setup(t => t.IsGenerationStateHealthy).Returns(false);
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());

            var answer = Mutate(CreateController().RotateToken(new RotateTokenRequest { EntityId = EntityId }));

            Assert.Equal("unhealthy", answer.Error);
            _tokens.Verify(t => t.TryRotateToken(It.IsAny<Guid>(), It.IsAny<string>(),
                out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny), Times.Never);
        }


        [Fact]
        public void RevokeToken_OwnToken_RevokedWithActor()
        {
            string actor = null;
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());
            _tokens.Setup(t => t.TryRevokeToken(EntityId, It.IsAny<string>(), It.IsAny<string>(),
                    out It.Ref<ApiTokenInfo>.IsAny))
                .Callback(new RevokeCallback((Guid _, string by, string reason, out ApiTokenInfo info) =>
                {
                    actor = by;
                    info = null;
                }))
                .Returns(true);

            var answer = Mutate(CreateController().RevokeToken(new RevokeTokenRequest
            {
                EntityId = EntityId,
                Reason = "leaked",
            }));

            Assert.True(answer.Ok);
            Assert.Equal("owner", actor);
        }


        [Fact]
        public void RevokeToken_WorksWithTokensDisabled()
        {
            // The kill switch keeps cookie list/revoke alive for cleanup on purpose.
            _config.Enabled = false;
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo());
            _tokens.Setup(t => t.TryRevokeToken(EntityId, It.IsAny<string>(), It.IsAny<string>(),
                    out It.Ref<ApiTokenInfo>.IsAny))
                .Returns(true);

            var answer = Mutate(CreateController().RevokeToken(new RevokeTokenRequest { EntityId = EntityId }));

            Assert.True(answer.Ok);
        }


        [Fact]
        public void RevokeToken_UnhealthyGenerations_Denied()
        {
            _tokens.Setup(t => t.IsGenerationStateHealthy).Returns(false);

            var answer = Mutate(CreateController().RevokeToken(new RevokeTokenRequest { EntityId = EntityId }));

            Assert.Equal("unhealthy", answer.Error);
        }


        [Fact]
        public void RevokeToken_ForeignToken_NotFound()
        {
            _tokens.Setup(t => t.GetTokenByEntityId(EntityId)).Returns(BuildInfo(ForeignOwnerId));

            var answer = Mutate(CreateController().RevokeToken(new RevokeTokenRequest { EntityId = EntityId }));

            Assert.Equal("not_found", answer.Error);
        }


        // ---- page -------------------------------------------------------------------

        [Fact]
        public void Index_ListsOnlyOwnTokensWithDegradedState()
        {
            var ownInfo = BuildInfo();
            _tokens.Setup(t => t.GetTokensByOwner(OwnerId)).Returns(new List<ApiTokenInfo> { ownInfo });
            _config.MaxTokensPerUser = 5;
            _tokens.Setup(t => t.CountQuotaEligibleTokens(OwnerId)).Returns(3);

            var result = Assert.IsType<ViewResult>(CreateController().Index());
            var model = Assert.IsType<ProfilePageViewModel>(result.Model);

            Assert.Equal("owner", model.UserName);
            Assert.Equal(3, model.QuotaUsed);
            Assert.Equal(5, model.QuotaMax);
            Assert.True(model.TokensEnabled);
            var token = Assert.Single(model.Tokens);
            Assert.Equal(EntityId, token.EntityId);

            _tokens.Verify(t => t.GetTokensByOwner(OwnerId), Times.Once);
        }


        // The list is keyed by the NAME, with the note as the secondary line and the
        // usage-tree path spelled exactly as the tree spells it — the EntityId is not
        // what the operator correlates by any more.
        [Fact]
        public void Index_RowCarriesTheNameTheNoteAndTheTreePath_WithTheLoginAsTheTreeSpellsIt()
        {
            var opsUser = new User("ops user") { Id = OwnerId };
            _users.Setup(u => u[OwnerId]).Returns(opsUser);

            _tokens.Setup(t => t.GetTokensByOwner(OwnerId)).Returns(new List<ApiTokenInfo>
            {
                BuildInfo(entityId: Guid.NewGuid()) with { Name = "ci runner", Note = "Grafana dashboard" },
                BuildInfo(entityId: Guid.NewGuid()) with { Name = "deploy", Note = null },
            });

            var tokens = PageModelOf(CreateController(opsUser).Index()).Tokens;

            Assert.Equal("ci runner", tokens[0].Name);
            Assert.Equal("Grafana dashboard", tokens[0].Note);
            Assert.Equal($"API tokens/By owner/{HSMServer.BackgroundServices.ApiTokenUsageNode.LoginSegment("ops user", OwnerId)}/ci runner", tokens[0].MonitoringPath);
            Assert.StartsWith("API tokens/By owner/ops_user~", tokens[0].MonitoringPath); // a rewritten login carries its owner's tag (#2247 review)
            Assert.Equal("deploy", tokens[1].Name);
            Assert.Null(tokens[1].Note);
            Assert.Equal($"API tokens/By owner/{HSMServer.BackgroundServices.ApiTokenUsageNode.LoginSegment("ops user", OwnerId)}/deploy", tokens[1].MonitoringPath);
        }


        [Fact]
        public void Index_DisabledButHealthy_ReportsBoth()
        {
            _config.Enabled = false;

            var model = PageModelOf(CreateController().Index());

            Assert.False(model.TokensEnabled);
            Assert.True(model.GenerationStateHealthy);
        }


        [Fact]
        public void Index_Timestamps_AreUnixMillisecondsNotDotNetTicks()
        {
            // Entity timestamps are .NET ticks (since 0001-01-01); feeding them to
            // new Date(ms) as-is rendered dates ~2000 years in the future. The page
            // projection must be true Unix milliseconds.
            var created = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            _tokens.Setup(t => t.GetTokensByOwner(OwnerId)).Returns(new List<ApiTokenInfo>
            {
                BuildInfo() with { CreatedAtUtc = created.Ticks },
            });

            var token = PageModelOf(CreateController().Index()).Tokens.Single();

            Assert.Equal(((DateTimeOffset)created).ToUnixTimeMilliseconds(), token.CreatedAtUnixMs);
        }


        [Fact]
        public void Index_ReadOnlyFlag_SurfacedOnTheRow()
        {
            _tokens.Setup(t => t.GetTokensByOwner(OwnerId)).Returns(new List<ApiTokenInfo>
            {
                BuildInfo(entityId: Guid.NewGuid()) with { ReadOnly = true },
                BuildInfo(entityId: Guid.NewGuid()) with { ReadOnly = false },
            });

            var flags = PageModelOf(CreateController().Index()).Tokens.Select(t => t.ReadOnly).ToList();

            Assert.Equal(new[] { true, false }, flags);
        }


        [Fact]
        public void Index_GenerationInvalidatedToken_IsDeadNotActive()
        {
            // An emergency-revoke generation advance leaves both row timestamps unset;
            // without comparing the at-issue stamps the row would list as "active" with
            // live lifecycle buttons while no longer authenticating, and would disagree
            // with the quota counter that already excludes it.
            _tokens.Setup(t => t.GlobalRevocationGeneration).Returns(5);
            _tokens.Setup(t => t.GetOwnerRevocationGeneration(OwnerId)).Returns(2);
            _tokens.Setup(t => t.GetTokensByOwner(OwnerId)).Returns(new List<ApiTokenInfo>
            {
                BuildInfo(entityId: Guid.NewGuid()) with { GlobalRevocationGenerationAtIssue = 4, OwnerRevocationGenerationAtIssue = 2 },
                BuildInfo(entityId: Guid.NewGuid()) with { GlobalRevocationGenerationAtIssue = 5, OwnerRevocationGenerationAtIssue = 1 },
                BuildInfo(entityId: Guid.NewGuid()) with { GlobalRevocationGenerationAtIssue = 5, OwnerRevocationGenerationAtIssue = 2, RevokedAtUtc = DateTime.UtcNow.Ticks },
            });

            var statuses = PageModelOf(CreateController().Index()).Tokens.Select(t => t.Status).ToList();

            Assert.Equal(new[] { "invalidated", "invalidated", "revoked" }, statuses);
        }


        // ---- helpers ------------------------------------------------------------------

        private static CreateTokenRequest BuildCreateRequest() => new()
        {
            Name = "ci runner",
            Note = "Grafana dashboard",
            ReadOnly = false,
        };

        private static ApiTokenInfo BuildInfo(Guid? owner = null, Guid? entityId = null) => new()
        {
            EntityId = entityId ?? EntityId,
            OwnerUserId = owner ?? OwnerId,
            Name = "token",
        };

        private static ProfilePageViewModel PageModelOf(IActionResult action) =>
            Assert.IsType<ProfilePageViewModel>(Assert.IsType<ViewResult>(action).Model);

        private static ProfileMutationResponse Mutate(IActionResult action) =>
            Assert.IsType<ProfileMutationResponse>(Assert.IsType<JsonResult>(action).Value);

        private void VerifyNoCreate() =>
            _tokens.Verify(t => t.TryCreateToken(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<string>(), out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny), Times.Never);

        private void SetupCreate(CreateTokenCallback callback, bool returns = true) =>
            _tokens.Setup(t => t.TryCreateToken(OwnerId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
                    out It.Ref<ApiTokenInfo>.IsAny, out It.Ref<string>.IsAny))
                .Callback(callback)
                .Returns(returns);

        private void SetupUpdateNote(UpdateNoteCallback callback, bool returns = true) =>
            _tokens.Setup(t => t.TryUpdateNote(EntityId, It.IsAny<string>(), out It.Ref<ApiTokenInfo>.IsAny))
                .Callback(callback)
                .Returns(returns);

        // Runs a create that must succeed and returns what the manager received.
        private (string name, string note, bool readOnly) CreateCapturing(CreateTokenRequest request)
        {
            (string, string, bool) received = default;

            SetupCreate((Guid _, string name, string note, bool readOnly, string ___,
                out ApiTokenInfo info, out string token) =>
            {
                received = (name, note, readOnly);
                info = BuildInfo();
                token = "hsm_pat_v1_fulltoken";
            });

            Assert.True(Mutate(CreateController().CreateToken(request)).Ok);

            return received;
        }


        private delegate void CreateTokenCallback(Guid owner, string name, string note, bool readOnly, string createdBy,
            out ApiTokenInfo entity, out string fullToken);

        private delegate void UpdateNoteCallback(Guid entityId, string note, out ApiTokenInfo entity);

        private delegate void RotateCallback(Guid entityId, string rotatedBy,
            out ApiTokenInfo entity, out string fullToken);

        private delegate void RevokeCallback(Guid entityId, string revokedBy, string reason, out ApiTokenInfo entity);
    }
}
