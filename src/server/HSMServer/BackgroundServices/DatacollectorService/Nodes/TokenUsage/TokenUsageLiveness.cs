using System;
using HSMServer.Authentication;

namespace HSMServer.BackgroundServices;

// The eviction sweep's slot rule (#2246, ADR-0028; composed like the
// #1403 review): a usage subtree keyed by (owner, name) lives while a LIVE
// token of one of the owners routing to it still holds that name — the
// manager's IsLive rule (revocation, rotation, generations) — AND that
// owner still exists. Owner deletion invalidates the credential (the auth
// handler rejects it) without touching the token row: nothing revokes an
// owner's tokens on deletion, and the retention cleaner never removes rows
// whose owner simply disappeared, so record liveness alone would keep the
// subtree immortal. The owner rides the SAME lookup — HasLiveTokenNamed is
// one index walk with no ApiTokenInfo projection per slot per tick. The
// owner existence check is the users indexer, as before.
internal static class TokenUsageLiveness
{
    // The ABSTENTION clause comes first: while IsGenerationStateHealthy is
    // false the index answers "not live" for EVERY token (Initialize clears
    // it for the whole duration of a reload), and stopping a slot's sensors
    // is undone only by a request — an unproven global state is not evidence
    // that any particular token died, so the sweep keeps everything that
    // tick instead. Unreachable today (Initialize runs once, from
    // InitStorages, before the collector's start delay) — the clause is the
    // cheap guard against any future re-init path turning one sweep tick
    // during an unhealthy window into permanent monitoring loss (#1403
    // review).
    //
    // The name is compared ORDINALLY, on purpose. The model compares names
    // case-insensitively (one live token per name whatever its case), but a
    // slot is keyed by the spelling its path shows — the server's sensor map
    // is ordinal too. Asked case-insensitively, the slot spelled "CI" would
    // be kept alive by a token spelled "ci": a subtree nothing routes to,
    // its rate sensors posting zeros for as long as "ci" lives, never
    // retired (a rate sensor that keeps posting never goes idle). Ordinally
    // that slot is dead and retires; the new spelling got a subtree of its
    // own with its first request.
    public static Func<Guid, string, bool> Compose(IApiTokenManager tokens, IUserManager users) =>
        (ownerUserId, tokenName) => !tokens.IsGenerationStateHealthy
                                    || (tokens.HasLiveTokenNamed(ownerUserId, tokenName, StringComparison.Ordinal)
                                        && users[ownerUserId] is not null);
}
