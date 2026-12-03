using System;
using System.Security.Claims;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Core.ChangeSets;
using HSMServer.Core.TableOfChanges;
using HSMServer.Middleware;
using HSMServer.Model.Authentication;
using HSMServer.Model.ManagementApi.ChangeSets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Model.ManagementApi
{
    // #1588 review round 4: when the request's undo group went terminal
    // mid-request (a rollback finishing during a multi-sensor import), the
    // remaining writes fork into a fresh group — and that forked group MUST
    // get a journal record for EVERY kind, or its undo points are reachable
    // from no surface (policy cache-layer records still carry the original,
    // terminal group id).
    //
    // #2001: the write initiator per principal shape — the one helper every
    // journaled write resolves its author through.
    public class ChangeSetRecorderTests
    {
        // #2001: the web UI's principal is the STORED user — UserProcessorMiddleware
        // replaces the cookie principal with the User object, which carries no
        // identity (ADR-0012). The helper read Identity.Name off it, found nothing
        // and journaled every web write as "api-token"; the name lives on the object.
        [Fact]
        public void InitiatorOf_ForTheStoredWebUser_NamesTheUser()
        {
            var initiator = ChangeSetRecorder.InitiatorOf(new User("alice"), NoUsers);

            Assert.Equal(InitiatorType.User, initiator.Type);
            Assert.Equal("alice", initiator.Info);
        }

        // The production shape, not a hand-rolled one: the principal the middleware
        // hands downstream is exactly what the administration services receive.
        [Fact]
        public async Task InitiatorOf_ForThePrincipalUserProcessorMiddlewareLeaves_NamesTheSignedInUser()
        {
            var users = new Mock<IUserManager>();
            users.Setup(u => u["alice"]).Returns(new User("alice"));

            var context = new DefaultHttpContext { User = CookiePrincipal("alice") };
            context.RequestServices = new ServiceCollection().AddSingleton(users.Object).BuildServiceProvider();

            InitiatorInfo initiator = null;
            Task ResolveInitiator(HttpContext inner)
            {
                initiator = ChangeSetRecorder.InitiatorOf(inner.User, users.Object);
                return Task.CompletedTask;
            }

            await new UserProcessorMiddleware(ResolveInitiator, users.Object).InvokeAsync(context);

            Assert.Equal(InitiatorType.User, initiator.Type);
            Assert.Equal("alice", initiator.Info);
        }

        // A token principal names its OWNER, never the fallback (#1384).
        [Fact]
        public void InitiatorOf_ForATokenPrincipal_NamesTheOwner()
        {
            var ownerId = Guid.NewGuid();
            var users = new Mock<IUserManager>();
            users.Setup(u => u[ownerId]).Returns(new User("api-owner"));

            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                authenticationType: HsmApiTokenDefaults.AuthenticationScheme,
                claims:
                [
                    new Claim(HsmApiTokenClaims.OwnerUserId, ownerId.ToString()),
                    new Claim(HsmApiTokenClaims.TokenId, new string('A', ApiTokenMaterial.TokenIdLength)),
                ]));

            var initiator = ChangeSetRecorder.InitiatorOf(principal, users.Object);

            Assert.Equal("api-owner", initiator.Info);
        }

        // A cookie principal that was NOT replaced (no middleware in front of the
        // service, the shape the service-seam suites use) keeps its identity name.
        [Fact]
        public void InitiatorOf_ForAnUnreplacedCookiePrincipal_NamesTheIdentity()
        {
            var initiator = ChangeSetRecorder.InitiatorOf(CookiePrincipal("web-admin"), NoUsers);

            Assert.Equal("web-admin", initiator.Info);
        }

        // Nothing to name — no owner, no stored user, no identity: the record
        // still gets an author, the `api-token` fallback.
        [Fact]
        public void InitiatorOf_ForANamelessPrincipal_FallsBackToApiToken()
        {
            var initiator = ChangeSetRecorder.InitiatorOf(new ClaimsPrincipal(), NoUsers);

            Assert.Equal(InitiatorType.User, initiator.Type);
            Assert.Equal("api-token", initiator.Info);
        }

        [Fact]
        public void Record_WhenTheGroupForks_WritesAJournalRecord_ForPolicyKindsToo()
        {
            var changeSetJournal = new Mock<IChangeSetJournal>();
            var forkedId = Guid.NewGuid();

            changeSetJournal.Setup(j => j.Append(It.IsAny<Guid>(), It.IsAny<InitiatorInfo>(),
                    It.IsAny<ChangeSetEntry>()))
                .Returns(forkedId);

            var journalService = new Mock<HSMServer.Core.Journal.IJournalService>();
            var recorder = new ChangeSetRecorder(changeSetJournal.Object, journalService.Object,
                NullLogger<ChangeSetRecorder>.Instance);

            var landed = recorder.Record(Guid.NewGuid(), InitiatorInfo.AsUser("alice"),
                new ChangeSetEntry
                {
                    Kind = ChangeSetEntryKind.SensorDataPolicies,
                    Operation = ChangeSetOperation.Update,
                    EntityId = Guid.NewGuid(),
                    ParentId = Guid.NewGuid(),
                    Path = "Root/svc",
                });

            Assert.Equal(forkedId, landed);

            journalService.Verify(s => s.AddRecord(It.Is<HSMServer.Core.Model.JournalRecordModel>(r =>
                r.ChangeSetId == forkedId.ToString() &&
                r.Kind == Core.Journal.JournalKinds.SensorDataPolicies &&
                r.ProductId != null)), Times.Once);
        }

        [Fact]
        public void Record_IntoAnOpenGroup_WritesNoJournalRecord_ForPolicyKinds()
        {
            // Policy kinds journal through the cache-layer records; the
            // recorder writes its own record only for template/schedule kinds
            // and for forks.
            var changeSetId = Guid.NewGuid();
            var changeSetJournal = new Mock<IChangeSetJournal>();

            changeSetJournal.Setup(j => j.Append(It.IsAny<Guid>(), It.IsAny<InitiatorInfo>(),
                    It.IsAny<ChangeSetEntry>()))
                .Returns(changeSetId);

            var journalService = new Mock<HSMServer.Core.Journal.IJournalService>();
            var recorder = new ChangeSetRecorder(changeSetJournal.Object, journalService.Object,
                NullLogger<ChangeSetRecorder>.Instance);

            recorder.Record(changeSetId, InitiatorInfo.AsUser("alice"), new ChangeSetEntry
            {
                Kind = ChangeSetEntryKind.SensorDataPolicies,
                Operation = ChangeSetOperation.Update,
                EntityId = Guid.NewGuid(),
                Path = "Root/svc",
            });

            journalService.Verify(s => s.AddRecord(It.IsAny<HSMServer.Core.Model.JournalRecordModel>()), Times.Never);
        }

        private static IUserManager NoUsers { get; } = Mock.Of<IUserManager>();

        private static ClaimsPrincipal CookiePrincipal(string name) => new(
            new ClaimsIdentity(authenticationType: "Cookies", claims: [new Claim(ClaimTypes.Name, name)]));
    }
}
