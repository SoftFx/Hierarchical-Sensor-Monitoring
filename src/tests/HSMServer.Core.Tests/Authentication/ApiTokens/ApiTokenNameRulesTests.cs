using System;
using System.Collections.Generic;
using HSMServer.Authentication;
using HSMServer.BackgroundServices;
using HSMServer.Core.Model.Requests;
using Xunit;

namespace HSMServer.Core.Tests.Authentication.ApiTokens
{
    // The rules of an API token's permanent name (#2246) on their own, and the
    // property behind the path half: every name the rules accept is a name the
    // server can place in the tree. Pinned against the server's own check of a
    // sensor path (BaseUpdateRequest.TryCheckRequest), character by character —
    // a name the profile accepts but the server's ingestion refuses would make a
    // token whose usage is never recorded and nothing says so (a refused value
    // only lands in the request's response, which the self-monitoring sender
    // does not read).
    public class ApiTokenNameRulesTests
    {
        // The smallest concrete update request: BaseUpdateRequest carries the
        // path check; IUpdateRequest is an empty marker. A record, because only
        // a record may derive from one.
        private sealed record PathProbe : BaseUpdateRequest
        {
            public PathProbe(Guid productId, string path) : base(productId, path) { }
        }


        [Theory]
        [InlineData("ci")]
        [InlineData("ci.prod")]
        [InlineData("CI runner — сборка")]
        [InlineData("a.b.c")]
        [InlineData("well-known.config")]
        public void IsValidName_AcceptsOrdinaryNames(string name) =>
            Assert.True(ApiTokenNameRules.IsValidName(name, out var problem), problem);

        [Theory]
        [InlineData("", "it is blank")]
        [InlineData(null, "it is blank")]
        [InlineData("ci/deploy", "it contains '/'")]
        [InlineData("CORP\\svc-grafana", "it contains '\\'")]
        [InlineData("ci\tdeploy", "it contains '\t'")]
        [InlineData(".hidden", "it starts with a dot")]
        [InlineData(".", "it starts with a dot")]
        [InlineData("..", "it starts with a dot")]
        public void IsValidName_RefusesANameTheTreeCannotHold_AndNamesTheRule(string name, string expectedProblem)
        {
            Assert.False(ApiTokenNameRules.IsValidName(name, out var problem));
            Assert.Equal(expectedProblem, problem);
            Assert.False(ApiTokenNameRules.IsPathSafe(name));
        }

        [Fact]
        public void IsValidName_RefusesANameOverAHundredCharacters_AndAcceptsTheHundredth()
        {
            Assert.Equal($"it is longer than {ApiTokenNameRules.MaxNameLength} characters",
                ProblemOf(new string('n', ApiTokenNameRules.MaxNameLength + 1)));
            Assert.Null(ProblemOf(new string('n', ApiTokenNameRules.MaxNameLength)));
        }


        // The pin: for every character a stored name may contain (control
        // characters are neutralized before a name is stored, surrogates only in
        // pairs), a name built around it is accepted by the rules only if the
        // server accepts the usage-tree path made from it. A character the
        // server starts refusing fails here, not in production.
        [Fact]
        public void EveryAcceptedName_MakesAUsagePathTheServerAccepts_CharacterByCharacter()
        {
            var refused = new List<string>();

            for (var c = (char)1; c < char.MaxValue; c++)
            {
                if (char.IsControl(c) || char.IsSurrogate(c))
                    continue;

                var name = $"a{c}b";

                if (ApiTokenNameRules.IsValidName(name, out _) && !ServerAcceptsUsagePath("ops.user", name, out var message))
                    refused.Add($"U+{(int)c:X4} ({message})");
            }

            Assert.Empty(refused);
        }


        // The pin is not vacuous: the server does refuse the characters the
        // rules refuse for its sake, and does accept a path made of a long but
        // valid name under a rewritten login.
        [Fact]
        public void TheServersOwnCheck_RefusesABackslash_AndAcceptsTheDeepestValidPath()
        {
            Assert.False(ServerAcceptsUsagePath("ops.user", "a\\b", out var message));
            Assert.Equal("Path has an invalid format.", message);

            Assert.False(ServerAcceptsUsagePath("ops.user", "a\tb", out _));

            Assert.True(ServerAcceptsUsagePath("a b", new string('n', ApiTokenNameRules.MaxNameLength), out _),
                "six path parts, the longest name: within the server's ten");

            // The segment as the tree spells it for a rewritten login carries an
            // owner tag; the server accepts it like any other segment (#2247 review).
            foreach (var login in new[] { "a b", "a/b", ".", "..", "...", "", "   ", null, "ci\r\nWARN fake", "üser 日本", "john_doe~1a2b3c4d5e6f" })
                Assert.True(ServerAcceptsSegment(ApiTokenUsageNode.LoginSegment(login, Guid.NewGuid()), "ci runner", out var why), $"login '{login}': {why}");
        }


        private static string ProblemOf(string name) =>
            ApiTokenNameRules.IsValidName(name, out var problem) ? null : problem;

        // The path the usage node builds for a token's sensor — its folder
        // spelled by the node itself, with one of the leaf sensors — through
        // the server's own check.
        private static bool ServerAcceptsUsagePath(string ownerLogin, string tokenName, out string message) =>
            ServerAcceptsSegment(ApiTokenUsageNode.LoginSegment(ownerLogin, Guid.NewGuid()), tokenName, out message);

        private static bool ServerAcceptsSegment(string loginSegment, string tokenName, out string message) =>
            new PathProbe(Guid.NewGuid(),
                    $"{ApiTokenUsageNode.UsagePath(loginSegment, tokenName)}/REST/Request rate")
                .TryCheckRequest(out message);
    }
}
