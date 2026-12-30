using System;
using System.Collections.Generic;
using HSMServer.ConcurrentStorage;

namespace HSMServer.Authentication
{
    // Authoritative in-memory index over durable API token records. Dedicated on purpose:
    // token creation must never go through the generic ConcurrentStorage.TryAdd, which
    // publishes to memory before persistence.
    //
    // Thread safety: the implementation is a singleton used from request threads. Mutation
    // methods serialize their whole read -> persist -> publish sequence, so concurrent
    // lifecycle calls cannot lose a revocation; read methods are lock-free and safe to call
    // concurrently with mutations. All DateTime parameters are UTC by contract: Kind.Local
    // converts, Kind.Unspecified is interpreted as UTC.
    public interface IApiTokenManager : IAsyncStorage
    {
        // False when the durable state was not fully provable at boot: the token-row scan
        // failed, or revocation generation state is missing, corrupt or regressed. Every
        // API token authentication must fail closed while this is false. Per-token
        // lifecycle results are also not trustworthy while this is false — after a failed
        // boot scan the in-memory index is empty, so TryRevokeToken reports false for
        // every token even though the durable rows survive and would authenticate again
        // once the storage problem clears. The management layer distinguishes the cases
        // on this flag: false + unhealthy = "do not trust per-token results, use the
        // emergency revoke"; false + healthy = "no such token".
        bool IsGenerationStateHealthy { get; }

        // Durable rows this boot rejected at load (key/payload mismatch, unloadable
        // shape), by the storage key they sit under — the orphans the retention sweep
        // exists to clear. Snapshot copy; empty means "none observed at the last load".
        IReadOnlyCollection<string> GetOrphanTokenIds();

        long GlobalRevocationGeneration { get; }

        // Current durable generation for the owner, missing-as-zero. An owner absent from
        // the index (no loadable records, e.g. after retention removed them) can hold a
        // durable value this accessor does not report; create/rotate read and cache the
        // durable value through a fallback, so newly minted tokens are always stamped
        // correctly regardless.
        long GetOwnerRevocationGeneration(Guid ownerUserId);

        // Lookup by the public TokenId; null when unknown. Results are verifier-free
        // projections (ApiTokenInfo): the stored verifier never crosses this interface.
        ApiTokenInfo GetToken(string tokenId);

        // Lifecycle-route lookup by the stable entity id; null when unknown.
        ApiTokenInfo GetTokenByEntityId(Guid entityId);

        List<ApiTokenInfo> GetTokensByOwner(Guid ownerUserId);

        // The single authentication decision for a presented bearer credential: strict
        // parse, index lookup, stored-or-dummy constant-time verifier compare (and still
        // false when no record was found — the compare result alone is never the
        // decision), then revoked/both-generation-stamps and boot health. Use
        // this from the handler instead of reassembling the checks from GetToken and the
        // generation accessors: every omitted predicate there is an authentication bypass.
        bool TryAuthenticate(string presentedToken, out ApiTokenInfo entity);

        // Records a successful authentication for last-used tracking. Coalesced: the
        // durable LastUsedAtUtc write happens on a background flush (bounded staleness is
        // the documented trade for this non-security-critical timestamp), so this never
        // blocks or fails the request. Unknown ids are ignored.
        void MarkUsed(string tokenId);

        // The liveness half of TryAuthenticate for callers that already hold a TokenId (an
        // evaluator re-checking a principal mid-request): the same IsLive rule — unrevoked,
        // current global and owner generations, healthy boot state — assembled
        // here so no consumer can reassemble it wrong. Like TryAuthenticate, this is the
        // only sanctioned way to judge a record's liveness from its id.
        bool IsTokenLive(string tokenId);

        // The slot rule of token-usage monitoring and the create-time uniqueness
        // rule in one walk (#2246, ADR-0028): true when the owner has a LIVE token
        // whose name equals `name` under `comparison` — unrevoked, current global
        // and owner generations, healthy boot state (the IsTokenLive rule). Lock-free;
        // the create path runs the same rule under the state lock. No ApiTokenInfo
        // projection is materialized (the sweep runs this over every monitored slot
        // on every tick).
        //
        // The comparison is the caller's, because the model and the tree compare
        // names differently. ApiTokenNameRules.NameComparison (case-insensitive)
        // for uniqueness: names that differ only in case are one name, so one of
        // them is "taken". StringComparison.Ordinal for the usage tree: a slot is
        // keyed by the spelling its path shows, so it lives only while a live token
        // is spelled exactly that way — a name re-created in another case is
        // another subtree, and the old spelling's slot must retire, not be kept
        // alive by the new one.
        bool HasLiveTokenNamed(Guid ownerUserId, string name, StringComparison comparison);

        // The narrow attribution projection for token-usage monitoring: resolves the
        // permanent NAME for a TokenId WITHOUT materializing the full ApiTokenInfo
        // projection (the owner id is already on the principal's claims; nothing else
        // is needed). The name is what the usage tree is keyed by.
        bool TryGetTokenName(string tokenId, out string name);

        // Creates a token with the fixed power profile of #1384: a full mirror of the
        // owner's rights, minus every write operation when readOnly. The name is the
        // permanent, path-safe name the usage tree shows (#2246); the note is optional
        // free text the owner may edit later (null = none). Persists first; publishes
        // to the authentication index only after the write. fullToken carries the
        // secret exactly once and is never stored or logged. Returns false — never
        // throws — while generation state is unhealthy or unreadable: no token is minted
        // against unproven generation values. The name must satisfy
        // ApiTokenNameRules (blank, over-long, path-unsafe or over-long-note input is
        // refused) and must be free among the owner's LIVE tokens — the uniqueness
        // check runs INSIDE the same state-lock hold as the configured MaxTokensPerUser
        // quota, so two concurrent creates cannot both take one name or both exceed the
        // cap; callers may still pre-check both for a friendly error, but the hard
        // bounds are here.
        bool TryCreateToken(Guid ownerUserId, string name, string note, bool readOnly, string createdBy,
            out ApiTokenInfo entity, out string fullToken);

        // Edits the note of a live token — the only mutable field of the model (the
        // name and the read-only flag are fixed at creation; rotation is the credential
        // swap). A blank note clears it. Returns false for a dead record (revoked or
        // generation-invalidated) and for an over-long note. A no-op edit succeeds
        // without a rewrite.
        bool TryUpdateNote(Guid entityId, string note, out ApiTokenInfo entity);

        // Rotation issues a completely fresh EntityId/TokenId/secret with the same
        // name, the same note and the same read-only flag (a pure credential swap —
        // changing the power is what revoke + create is for) and atomically revokes
        // the source token in the same durable write. Refused, like creation, while
        // generation state is unhealthy or unreadable, and for a dead source token —
        // revoked, or invalidated by an emergency revoke generation.
        bool TryRotateToken(Guid entityId, string rotatedBy,
            out ApiTokenInfo entity, out string fullToken);

        // Revocation is immediate and idempotent — for any token visible in the index.
        // False means "not live in the index": either genuinely unknown, or the index is
        // untrustworthy (IsGenerationStateHealthy false after a failed boot scan — the
        // durable row still exists). In the latter case the operator's lever is the
        // emergency revoke (AdvanceGlobalRevocationGeneration /
        // AdvanceOwnerRevocationGeneration), which bypasses the index entirely and
        // invalidates the token durably.
        bool TryRevokeToken(Guid entityId, string revokedBy, string reason, out ApiTokenInfo entity);

        // Advances the durable generation (persist first), then publishes it to
        // authentication — every token issued at an older generation stops authenticating
        // immediately. Throws on storage failure: no partial state is published, and a
        // throw means the emergency revoke DID NOT happen — in-memory and durable values
        // stay consistent at the old generation and every previously valid token keeps
        // authenticating. Callers must not swallow the exception.
        long AdvanceGlobalRevocationGeneration();

        // Retention removal, atomic across the durable row and the live index (both steps
        // under the manager's state lock, so a concurrent revoke/rotate cannot rewrite a
        // row the removal just deleted and resurrect it after restart). A TokenId absent
        // from the live index still gets its durable row deleted — rows rejected at load
        // (future EntityVersion, foreign VersionByte, ...) are exactly the orphans
        // retention exists to clear. False when no durable row was removed.
        bool TryRemoveToken(string tokenId);

        // Advances the durable owner generation (persist first), then publishes it to
        // authentication — every token of that owner issued at an older generation stops
        // authenticating immediately. Same throw contract as
        // AdvanceGlobalRevocationGeneration: a throw means the revoke did not happen and
        // must surface.
        long AdvanceOwnerRevocationGeneration(Guid ownerUserId);

        // Tokens counted by MaxTokensPerUser: individually active (not revoked) and issued
        // at the current global and owner revocation generations. Revoked, orphaned and
        // generation-invalidated records never count.
        int CountQuotaEligibleTokens(Guid ownerUserId);

        // The same liveness rule counted across every owner: how many tokens an
        // emergency revoke-all would currently invalidate. Advisory audit metadata for
        // the emergency surface — computed before the generation advance, not
        // transactional with it (a token created between the count and the advance is
        // simply missed by the number while still being invalidated by the revoke).
        // Reports 0 while the index is unhealthy-empty after a failed boot scan; the
        // revoke itself does not depend on the count.
        int CountQuotaEligibleTokensGlobally();

        // Reconciliation half of the emergency revoke: generation-invalidated rows (no
        // per-row RevokedAtUtc, at-issue stamps older than the current generations)
        // keep their RevokedAtUtc null until this stamps them — retention cannot reap a
        // row without a death timestamp, so unstamped rows would accumulate forever.
        // Stamps up to `limit` rows per call with RevokedBy = EmergencyRevokedBy and
        // returns how many were stamped; rows whose write failed stay unstamped and are
        // retried by the next call (the retention sweep drives this periodically).
        // Stamping is purely cosmetic-to-retention: the generations already killed the
        // tokens, and this never touches live or already-revoked rows.
        //
        // Refuses (returns 0) while IsGenerationStateHealthy is false, by the same rule
        // that makes minting refuse: the stamp is a durable, irreversible revocation
        // derived from the generation values, and an unhealthy state is exactly the
        // unproven input that must not produce one — a failed generation read leaves
        // the in-memory counters at zero (every loaded row would look invalidated) and
        // a regressed counter sits below rows at issue. Reconciliation simply waits for
        // a healthy boot; invalidated rows accumulate their delay, nothing else.
        int StampGenerationInvalidatedTokens(int limit);
    }
}
