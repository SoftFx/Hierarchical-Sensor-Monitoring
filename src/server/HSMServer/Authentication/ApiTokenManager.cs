using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Core.DataLayer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HSMServer.Authentication
{
    // Authoritative in-memory authentication index over durable ApiTokenEntity rows.
    //
    // Publication discipline (initiative: fine-grained API token authentication): every
    // mutation persists through IDatabaseCore FIRST and publishes to the in-memory index
    // only after a successful write; a failed write leaves neither durable nor live state.
    // Creation and rotation never go through the generic ConcurrentStorage.TryAdd — the
    // database worker serializes the TokenId existence check with the write, and a collision
    // retries with a completely new id/secret pair.
    //
    // Thread safety: the manager is a singleton reached from request threads. Every
    // lifecycle mutation and every generation advance runs its whole read -> persist ->
    // publish sequence under _stateLock, so a note edit/rotate derived from a
    // pre-revocation snapshot can never durably overwrite a revocation. Readers take no
    // lock and walk lock-free snapshot-safe structures only.
    public sealed class ApiTokenManager : IApiTokenManager
    {
        private const int MaxInsertAttempts = 3;

        // Revocation reasons and actor fields (createdBy/rotatedBy/revokedBy).
        private const int MaxFreeTextLength = 256;

        // The actor stamped on rows the retention sweep reconciles after an emergency
        // revoke: the row's own record says only that a generation advance (not a
        // personal revoke) killed it — the initiator and reason live in the journal's
        // audit record, not on every row.
        public const string EmergencyRevokedBy = "emergency";

        // How often pending last-used timestamps reach the durable row. With a failed
        // flush the pending entry survives and retries on the next tick.
        private static readonly TimeSpan LastUsedFlushInterval = TimeSpan.FromSeconds(30);

        private readonly IDatabaseCore _databaseCore;
        private readonly ILogger<ApiTokenManager> _logger;

        // Held as the live config reference (not a snapshot of MaxTokensPerUser): the
        // Settings page already mutates this singleton's Enabled at runtime, and a
        // snapshot would silently diverge from the UI the moment MaxTokensPerUser
        // becomes editable too. Read inside the state lock.
        private readonly ServerConfiguration.ApiTokensConfig _config;

        // Serializes the whole read -> persist -> publish sequence of lifecycle mutations
        // and generation advances. One lock instead of per-entity striping: these are
        // low-frequency administrative operations, and a single gate also makes the
        // generation snapshot reads of create/rotate consistent with advances.
        private readonly object _stateLock = new();

        private readonly ConcurrentDictionary<string, ApiTokenEntity> _tokensByTokenId = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, string> _tokenIdByEntityId = new();

        // Owner side of the index. The values are concurrent sets rather than HashSet:
        // readers enumerate them on request threads while a mutation publishes concurrently.
        private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, byte>> _tokenIdsByOwner = new();
        private readonly ConcurrentDictionary<Guid, long> _ownerGenerations = new();

        // Last-used coalescing: the latest observed use per token id, flushed durably by a
        // background timer. LastUsedAtUtc is operational metadata; the bounded staleness of
        // this write is the documented trade for keeping it off the request path.
        private readonly ConcurrentDictionary<string, long> _pendingLastUsed = new(StringComparer.Ordinal);
        private readonly Timer _lastUsedFlushTimer;

        // Durable rows rejected at boot (key/payload mismatch, unloadable shape) — the
        // orphans retention exists to clear. Keyed by the STORAGE key (for a key/payload
        // mismatch that is the key's id, not the payload's); populated at load, pruned by
        // TryRemoveToken. Bounded: a damaged store with more distinct orphans than the
        // cap keeps the overflow only in the log, and the next boot re-observes them.
        private readonly ConcurrentDictionary<string, byte> _orphanTokenIds = new(StringComparer.Ordinal);
        private const int OrphanRegistryCapacity = 10_000;

        // Volatile by convention: read on every authentication, flipped only during load or
        // advance. False means every API token authentication must fail closed.
        private volatile bool _isGenerationStateHealthy;

        // Written under _stateLock, read lock-free on the authentication and quota paths:
        // Volatile.Read/Write give the visibility and the atomic 64-bit read that a plain
        // long field cannot guarantee on every runtime (volatile long is not legal C#).
        private long _globalGeneration;


        // Production ctor: the config is required — a security bound whose silent
        // fallback is "no bound" is the wrong default, and .NET DI would happily
        // satisfy an optional null parameter, quietly disarming the quota.
        public ApiTokenManager(IDatabaseCore databaseCore, ILogger<ApiTokenManager> logger,
            ServerConfiguration.ApiTokensConfig config)
        {
            _databaseCore = databaseCore ?? throw new ArgumentNullException(nameof(databaseCore));

            // A null logger would NRE inside the catch blocks that make Try* return false
            // — the failure would escape as an exception from a never-throws contract.
            _logger = logger ?? NullLogger<ApiTokenManager>.Instance;

            ArgumentNullException.ThrowIfNull(config);

            _config = config;

            _lastUsedFlushTimer = new Timer(_ => FlushPendingLastUsed(), null,
                LastUsedFlushInterval, LastUsedFlushInterval);
        }

        // Test-only convenience (no quota bound), the pattern ApiTokenInvalidAttemptLimiter
        // uses: 0 = unlimited is reachable ONLY through this ctor — the production ctor
        // takes the validated config, and ApiTokensConfig.Validate() rejects
        // MaxTokensPerUser < 1, so a null config throws rather than disarming the quota.
        internal ApiTokenManager(IDatabaseCore databaseCore, ILogger<ApiTokenManager> logger)
            : this(databaseCore, logger, new ServerConfiguration.ApiTokensConfig { MaxTokensPerUser = 0 })
        {
        }


        public bool IsGenerationStateHealthy => _isGenerationStateHealthy;

        // Durable rows this boot rejected at load (the storage key they sit under), for
        // the retention sweep to clear. Snapshot copy: retention runs on a background
        // pass and must not enumerate the live registry. An empty registry means "no
        // orphans observed at the last load", never "no orphans exist" — rows damaged
        // after boot are only re-observed on the next restart.
        public IReadOnlyCollection<string> GetOrphanTokenIds() => _orphanTokenIds.Keys.ToArray();

        public long GlobalRevocationGeneration => Volatile.Read(ref _globalGeneration);


        public Task Initialize()
        {
            // Fail closed until the whole durable state — token rows and generation rows —
            // is proven readable and consistent. A swallowed scan failure would present an
            // empty index as a fresh install: every existing token would silently stop
            // authenticating while health reports true.
            _isGenerationStateHealthy = false;

            var tokensLoaded = LoadTokens();
            var generationsLoaded = LoadGenerations();

            if (tokensLoaded && generationsLoaded)
                _isGenerationStateHealthy = true;

            _logger.LogInformation(
                "API token index initialized: {TokenCount} tokens, global generation {Generation}, healthy = {Healthy}",
                _tokensByTokenId.Count, GlobalRevocationGeneration, _isGenerationStateHealthy);

            return Task.CompletedTask;
        }

        public ApiTokenInfo GetToken(string tokenId) =>
            ToInfo(GetEntity(tokenId));

        public ApiTokenInfo GetTokenByEntityId(Guid entityId) =>
            _tokenIdByEntityId.TryGetValue(entityId, out var tokenId) ? GetToken(tokenId) : null;

        public List<ApiTokenInfo> GetTokensByOwner(Guid ownerUserId)
        {
            if (!_tokenIdsByOwner.TryGetValue(ownerUserId, out var tokenIds))
                return [];

            var tokens = new List<ApiTokenInfo>();

            // Direct enumeration of the concurrent set: .Keys would take every internal
            // lock and materialize a snapshot list just to be walked once.
            foreach (var entry in tokenIds)
                if (GetEntity(entry.Key) is { } token)
                    tokens.Add(ToInfo(token));

            return tokens;
        }

        public long GetOwnerRevocationGeneration(Guid ownerUserId) => _ownerGenerations.GetValueOrDefault(ownerUserId);


        public bool TryCreateToken(Guid ownerUserId, string name, string note, bool readOnly, string createdBy,
            out ApiTokenInfo entity, out string fullToken)
        {
            entity = null;
            fullToken = null;

            // Over-length input is rejected, not silently shortened — an operator's
            // token must not be named (or annotated) something other than what they
            // typed. (Actor fields and revocation reasons still truncate: a revocation
            // must never be blocked by an over-long reason.)
            if (name is not null && name.Trim().Length > ApiTokenNameRules.MaxNameLength)
                return false;
            if (note is not null && note.Trim().Length > ApiTokenNameRules.MaxNoteLength)
                return false;

            var sanitizedName = Sanitize(name, ApiTokenNameRules.MaxNameLength);
            var sanitizedNote = Sanitize(note, ApiTokenNameRules.MaxNoteLength);

            // The name is a tree-path segment and the uniqueness key of the usage
            // subtree: the rule set is the hard gate here, not only the controller's.
            if (ownerUserId == Guid.Empty)
                return false;

            if (!ApiTokenNameRules.IsValidName(sanitizedName, out var problem))
            {
                _logger.LogWarning("API token creation refused: the name breaks a rule ({Problem})", problem);
                return false;
            }

            var sanitizedCreatedBy = Sanitize(createdBy, MaxFreeTextLength);

            lock (_stateLock)
            {
                // A token minted against unproven generation state would work until the
                // operator repairs the generation rows and restarts — then be silently
                // generation-invalidated forever. Refuse instead of minting it.
                if (!IsGenerationStateHealthy)
                {
                    _logger.LogWarning("API token creation refused: revocation generation state is not healthy");
                    return false;
                }

                // Hard quota bound, serialized with creation itself: a caller-side
                // pre-check races another concurrent create past the same count, so the
                // cap is enforced on the same lock that mints. 0 = unlimited is
                // reachable only through the internal test ctor; the production config
                // is validated to >= 1.
                if (_config.MaxTokensPerUser > 0 && CountQuotaEligibleTokens(ownerUserId) >= _config.MaxTokensPerUser)
                {
                    _logger.LogWarning("API token creation refused: owner {OwnerUserId} is at the token quota ({Quota})",
                        ownerUserId, _config.MaxTokensPerUser);
                    return false;
                }

                // Hard name-uniqueness bound, on the same lock and for the same reason:
                // two concurrent creates cannot both pass a caller-side check and take
                // one name. Only LIVE tokens hold their name — a revoked or
                // generation-invalidated record frees it at once (#2246).
                if (HasLiveTokenNamed(ownerUserId, sanitizedName, ApiTokenNameRules.NameComparison))
                {
                    _logger.LogWarning("API token creation refused: owner {OwnerUserId} already has a live token named {TokenName}",
                        ownerUserId, sanitizedName);
                    return false;
                }

                // Both stamps are captured before the retry loop and inside a try: an
                // unreadable generation row must fail the Try* contract with false, not
                // escape as an exception from the middle of candidate construction.
                if (!TryCaptureGenerations(ownerUserId, out var globalGenerationAtIssue, out var ownerGenerationAtIssue))
                    return false;

                for (var attempt = 1; attempt <= MaxInsertAttempts; attempt++)
                {
                    var material = ApiTokenMaterial.Generate();

                    // One clock for the row's creation and its naming: they are the
                    // same event.
                    var now = DateTime.UtcNow.Ticks;

                    var candidate = new ApiTokenEntity
                    {
                        EntityVersion = 1,
                        EntityId = Guid.NewGuid(),
                        TokenId = material.TokenId,
                        VersionByte = ApiTokenMaterial.CurrentVersionByte,
                        Verifier = ApiTokenVerifier.ComputeVerifier(ApiTokenMaterial.CurrentVersionByte, material.TokenIdBytes, material.SecretBytes),
                        OwnerUserId = ownerUserId,
                        GlobalRevocationGenerationAtIssue = globalGenerationAtIssue,
                        OwnerRevocationGenerationAtIssue = ownerGenerationAtIssue,
                        Name = sanitizedName,
                        NamedAtUtc = now,
                        Description = sanitizedNote,
                        ReadOnly = readOnly,
                        // The dormant grant list is always written EMPTY (#1384): a
                        // default ImmutableArray is not serializable and a non-empty
                        // one would fail closed at the next load anyway.
                        Grants = [],
                        CreatedAtUtc = now,
                        CreatedBy = sanitizedCreatedBy,
                    };

                    ApiTokenMaterial.Clear(material.SecretBytes);

                    try
                    {
                        // Collision returns false: discard the whole candidate, new id/secret pair.
                        if (!_databaseCore.TryInsertApiToken(candidate))
                            continue;

                        // Published only after the durable write succeeded.
                        Publish(candidate);

                        entity = ToInfo(candidate);
                        fullToken = ApiTokenMaterial.FormatToken(material.TokenId, material.Secret);

                        return true;
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, "API token persistence failed during create; no token was created");

                        return false;
                    }
                }
            }

            _logger.LogError("API token creation gave up after {Attempts} TokenId collisions", MaxInsertAttempts);

            return false;
        }


        public bool TryUpdateNote(Guid entityId, string note, out ApiTokenInfo entity)
        {
            entity = null;

            // Over-length note is rejected, not silently shortened — the owner learns
            // the text they typed is not storable instead of getting a different note.
            if (note is not null && note.Trim().Length > ApiTokenNameRules.MaxNoteLength)
                return false;

            // Blank or control-only input sanitizes to null: the note is cleared.
            var sanitizedNote = Sanitize(note, ApiTokenNameRules.MaxNoteLength);

            lock (_stateLock)
            {
                if (!TryGetTrackedToken(entityId, out var current))
                    return false;

                // A revoked token is terminal; "edit succeeded" on a dead record would be
                // a misleading result for the management layer.
                if (current.RevokedAtUtc is not null)
                    return false;

                // A generation-invalidated record (emergency revoke advances the generation
                // without touching the row) is exactly as dead even though RevokedAtUtc
                // stays null on it.
                if (!TryCaptureGenerations(current.OwnerUserId, out var globalGeneration, out var ownerGeneration))
                    return false;

                if (!IsIssuedAtCurrentGenerations(current, globalGeneration, ownerGeneration))
                    return false;

                // A no-op edit succeeds without a durable write — nothing changed, so
                // there is nothing to persist.
                if (sanitizedNote == current.Description)
                {
                    entity = ToInfo(current);

                    return true;
                }

                return TryPersistAndPublish(current with { Description = sanitizedNote }, out entity);
            }
        }


        public bool TryRotateToken(Guid entityId, string rotatedBy,
            out ApiTokenInfo entity, out string fullToken)
        {
            entity = null;
            fullToken = null;

            lock (_stateLock)
            {
                // Same refusal as create: a replacement minted against unproven generation
                // state would be silently invalidated after repair and restart.
                if (!IsGenerationStateHealthy)
                {
                    _logger.LogWarning("API token rotation refused: revocation generation state is not healthy");
                    return false;
                }

                if (!TryGetTrackedToken(entityId, out var current))
                    return false;

                if (current.RevokedAtUtc is not null)
                    return false;

                // Captured under _stateLock; inside a try, so an unreadable
                // generation row fails the Try* contract with false instead of throwing.
                if (!TryCaptureGenerations(current.OwnerUserId, out var globalGenerationAtIssue, out var ownerGenerationAtIssue))
                    return false;

                // A generation-invalidated source (an emergency revoke advanced the
                // generation without touching the row) is as dead as a revoked one.
                // Without this check the replacement would be stamped with the current
                // generations — a live credential silently undoing the emergency revoke.
                if (!IsIssuedAtCurrentGenerations(current, globalGenerationAtIssue, ownerGenerationAtIssue))
                {
                    _logger.LogWarning("API token rotation refused: token entity {EntityId} is invalidated by a revocation generation",
                        current.EntityId);

                    return false;
                }

                var sanitizedRotatedBy = Sanitize(rotatedBy, MaxFreeTextLength);

                for (var attempt = 1; attempt <= MaxInsertAttempts; attempt++)
                {
                    var material = ApiTokenMaterial.Generate();

                    // Stamped per attempt so a collision retry never persists a pre-retry timestamp.
                    var now = DateTime.UtcNow.Ticks;

                    var replacement = new ApiTokenEntity
                    {
                        EntityVersion = 1,
                        EntityId = Guid.NewGuid(),
                        TokenId = material.TokenId,
                        VersionByte = ApiTokenMaterial.CurrentVersionByte,
                        Verifier = ApiTokenVerifier.ComputeVerifier(ApiTokenMaterial.CurrentVersionByte, material.TokenIdBytes, material.SecretBytes),
                        OwnerUserId = current.OwnerUserId,
                        GlobalRevocationGenerationAtIssue = globalGenerationAtIssue,
                        OwnerRevocationGenerationAtIssue = ownerGenerationAtIssue,
                        // The permanent name and the note ride over unchanged — the
                        // usage subtree is keyed by the name, so the replacement keeps
                        // the node and its history (#2246). The name marker rides with
                        // the name: a source whose boot migration write failed is
                        // re-migrated at the next boot as this row.
                        Name = current.Name,
                        NamedAtUtc = current.NamedAtUtc,
                        Description = current.Description,
                        // The power profile survives rotation unchanged: rotation is a pure
                        // credential swap, and changing a token's power is what
                        // revoke + create is for (#1384).
                        ReadOnly = current.ReadOnly,
                        Grants = [],
                        CreatedAtUtc = now,
                        // The original creator survives rotation for the audit trail; the
                        // rotating actor is recorded separately. Once retention removes the
                        // source row, RotatedFromEntityId alone cannot answer "who minted
                        // this lineage".
                        CreatedBy = current.CreatedBy,
                        RotatedAtUtc = now,
                        RotatedBy = sanitizedRotatedBy,
                        RotatedFromEntityId = current.EntityId,
                    };

                    // The source token is revoked in the same atomic write that inserts the
                    // replacement; both take effect together or not at all.
                    var revokedOld = current with { RevokedAtUtc = now, RevokedBy = sanitizedRotatedBy, RevocationReason = "rotated" };

                    ApiTokenMaterial.Clear(material.SecretBytes);

                    try
                    {
                        if (!_databaseCore.TryRotateApiToken(revokedOld, replacement))
                            continue;

                        Publish(revokedOld);
                        Publish(replacement);

                        entity = ToInfo(replacement);
                        fullToken = ApiTokenMaterial.FormatToken(material.TokenId, material.Secret);

                        return true;
                    }
                    catch (Exception e)
                    {
                        _logger.LogError(e, "API token persistence failed during rotation; the source token is unchanged");

                        return false;
                    }
                }
            }

            _logger.LogError("API token rotation gave up after {Attempts} TokenId collisions", MaxInsertAttempts);

            return false;
        }


        public bool TryRevokeToken(Guid entityId, string revokedBy, string reason, out ApiTokenInfo entity)
        {
            entity = null;

            lock (_stateLock)
            {
                if (!TryGetTrackedToken(entityId, out var current))
                    return false;

                // Idempotent: revoking an already revoked token succeeds without a rewrite.
                if (current.RevokedAtUtc is not null)
                {
                    entity = ToInfo(current);
                    return true;
                }

                var revoked = current with
                {
                    RevokedAtUtc = DateTime.UtcNow.Ticks,
                    RevokedBy = Sanitize(revokedBy, MaxFreeTextLength),
                    RevocationReason = Sanitize(reason, MaxFreeTextLength),
                };

                return TryPersistAndPublish(revoked, out entity);
            }
        }


        public long AdvanceGlobalRevocationGeneration()
        {
            // Durable advance first; the in-memory value publishes only after it persisted.
            // Both steps under _stateLock: the worker serializes its read+write, so the
            // durable counter is monotonic, and serialized publication can never regress
            // the in-memory value below the durable one.
            lock (_stateLock)
            {
                var next = _databaseCore.AdvanceGlobalRevocationGeneration();

                Volatile.Write(ref _globalGeneration, next);

                return next;
            }
        }

        public long AdvanceOwnerRevocationGeneration(Guid ownerUserId)
        {
            lock (_stateLock)
            {
                var next = _databaseCore.AdvanceOwnerRevocationGeneration(ownerUserId);

                _ownerGenerations[ownerUserId] = next;

                return next;
            }
        }


        // Retention removal, atomic across both states: the durable delete and the index
        // unpublish happen inside ONE _stateLock hold. Splitting them (deleting the row
        // outside the lock, then unpublishing) would let a concurrent revoke/rotate —
        // blind writes that do not check the row still exists — rewrite the just-deleted
        // row between the two steps and resurrect it after the next restart. A TokenId
        // absent from the live index still gets its durable row deleted: rows rejected
        // at load (future EntityVersion, foreign VersionByte, ...) are exactly the
        // orphans retention exists to clear. False when no durable row was removed.
        public bool TryRemoveToken(string tokenId)
        {
            if (tokenId is null)
                return false;

            lock (_stateLock)
            {
                if (!_tokensByTokenId.TryGetValue(tokenId, out var entity))
                {
                    var orphanRemoved = _databaseCore.RemoveApiToken(tokenId);

                    if (orphanRemoved)
                        _orphanTokenIds.TryRemove(tokenId, out _);

                    return orphanRemoved;
                }

                if (!_databaseCore.RemoveApiToken(tokenId))
                    return false;

                _tokensByTokenId.TryRemove(tokenId, out _);
                _orphanTokenIds.TryRemove(tokenId, out _);
                _tokenIdByEntityId.TryRemove(entity.EntityId, out _);

                // The emptied owner bucket stays on purpose: removing it would let a
                // lock-free reader that already captured the reference enumerate a
                // detached dictionary while a create republishes into a fresh one — a
                // quota undercount window the moment MaxTokensPerUser lands.
                if (_tokenIdsByOwner.TryGetValue(entity.OwnerUserId, out var tokenIds))
                    tokenIds.TryRemove(tokenId, out _);

                return true;
            }
        }


        // The single authentication decision, assembled once so a handler cannot get the
        // order or the set wrong: strict parse (no database access for garbage) → index
        // lookup by the canonical TokenId text → stored-or-dummy constant-time verifier
        // compare → and STILL fail when no record was found (the compare result alone is
        // never the decision) → liveness (revoked/expired/both generation stamps) → boot
        // health. Decoded buffers are zeroed on every path.
        public bool TryAuthenticate(string presentedToken, out ApiTokenInfo entity)
        {
            entity = null;

            if (!ApiTokenMaterial.TryParse(presentedToken, out var tokenIdBytes, out var secretBytes))
                return false;

            byte[] candidateVerifier = null;

            try
            {
                candidateVerifier = ApiTokenVerifier.ComputeVerifier(
                    ApiTokenMaterial.CurrentVersionByte, tokenIdBytes, secretBytes);

                var token = GetEntity(ApiTokenMaterial.TokenIdOf(presentedToken));

                if (token is null)
                {
                    // Equal work for the unknown-id path, then fail regardless: no
                    // presentable credential can authenticate without a stored record.
                    _ = ApiTokenVerifier.Verify(candidateVerifier, ApiTokenVerifier.DummyVerifier);

                    return false;
                }

                if (!ApiTokenVerifier.Verify(candidateVerifier, token.Verifier))
                    return false;

                if (!IsGenerationStateHealthy || !IsLive(token,
                        GlobalRevocationGeneration, GetOwnerRevocationGeneration(token.OwnerUserId)))
                    return false;

                entity = ToInfo(token);

                return true;
            }
            finally
            {
                // Consistent with the file's zeroing discipline, even though this is a
                // hash of the secret rather than the secret itself.
                if (candidateVerifier is not null)
                    Array.Clear(candidateVerifier, 0, candidateVerifier.Length);

                ApiTokenMaterial.Clear(secretBytes);
                ApiTokenMaterial.Clear(tokenIdBytes);
            }
        }


        public void MarkUsed(string tokenId)
        {
            // Only ids live in the index: a MarkUsed for anything else (including a token
            // removed between authentication and this call) is a no-op, and the dictionary
            // value keeps the LATEST observed use so the flush writes one monotonic value.
            if (tokenId is not null && _tokensByTokenId.ContainsKey(tokenId))
                _pendingLastUsed[tokenId] = DateTime.UtcNow.Ticks;
        }

        public bool IsTokenLive(string tokenId)
        {
            if (tokenId is null)
                return false;

            var token = GetEntity(tokenId);

            if (token is null)
                return false;

            // Same predicate family as TryAuthenticate's post-verifier checks: boot
            // health gates everything, and the record must be live against a single
            // snapshot of both generations.
            return IsGenerationStateHealthy && IsLive(token,
                GlobalRevocationGeneration, GetOwnerRevocationGeneration(token.OwnerUserId));
        }

        // The slot rule of token-usage monitoring and the create-time uniqueness rule
        // in one walk (#2246, ADR-0028; the comparison is the caller's — see the
        // interface). The owner's bucket is walked directly (no .Keys snapshot) and
        // no ApiTokenInfo projection is built — the eviction sweep runs this over
        // every monitored slot on every tick. Lock-free: readers may call it from
        // request threads; the create path runs it under _stateLock as its hard
        // uniqueness check, where it is exact rather than advisory. A row still
        // awaiting its boot migration (its write failed) counts under the text
        // the profile list shows for it: the list and uniqueness agree, and the
        // next boot turns that text into the note and frees the name (#2247
        // review).
        public bool HasLiveTokenNamed(Guid ownerUserId, string name, StringComparison comparison)
        {
            // The same gate as IsTokenLive: while the boot state is unproven the
            // index answers "not live" for every token. The callers that act on the
            // answer already refuse or abstain on this flag first (minting, the
            // sweep); a caller that only asks must not be told otherwise.
            if (!IsGenerationStateHealthy || string.IsNullOrEmpty(name) ||
                !_tokenIdsByOwner.TryGetValue(ownerUserId, out var tokenIds))
                return false;

            // One snapshot of both generations for the whole walk, so every token is
            // judged against the same pair of values.
            var globalGeneration = GlobalRevocationGeneration;
            var ownerGeneration = GetOwnerRevocationGeneration(ownerUserId);

            foreach (var entry in tokenIds)
                if (_tokensByTokenId.TryGetValue(entry.Key, out var token) &&
                    IsLive(token, globalGeneration, ownerGeneration) &&
                    string.Equals(token.Name, name, comparison))
                    return true;

            return false;
        }

        public bool TryGetTokenName(string tokenId, out string name)
        {
            if (GetEntity(tokenId) is { } token)
            {
                name = token.Name;
                return true;
            }

            name = null;
            return false;
        }

        // Durable half of last-used coalescing, on the flush timer. Each token's
        // read-modify-write runs under _stateLock so it serializes with lifecycle
        // mutations: a flushed timestamp can never overwrite a revocation written
        // concurrently. Records are never mutated in place — the update is a copy,
        // persisted first and then republished, like every other mutation here. A failed
        // write keeps the pending entry for the next tick.
        private void FlushPendingLastUsed()
        {
            foreach (var (tokenId, usedAtTicks) in _pendingLastUsed)
            {
                var pending = KeyValuePair.Create(tokenId, usedAtTicks);

                try
                {
                    lock (_stateLock)
                    {
                        if (!_tokensByTokenId.TryGetValue(tokenId, out var token))
                        {
                            // Retention or a rebuild removed it — nothing to update.
                            _pendingLastUsed.TryRemove(pending);
                            continue;
                        }

                        // Monotonic: a stale pending entry (e.g. held across a flush
                        // failure) must never move LastUsedAtUtc backwards.
                        var newLastUsed = Math.Max(token.LastUsedAtUtc ?? 0, usedAtTicks);
                        if (newLastUsed == token.LastUsedAtUtc)
                        {
                            _pendingLastUsed.TryRemove(pending);
                            continue;
                        }

                        var updated = token with { LastUsedAtUtc = newLastUsed };

                        _databaseCore.PutApiToken(updated);
                        Publish(updated);

                        // Exact-pair removal: a value MarkUsed stored after this pass
                        // started is fresher and stays for the next tick.
                        _pendingLastUsed.TryRemove(pending);
                    }
                }
                catch (Exception ex)
                {
                    // Operational metadata only: log, keep the entry, retry next tick.
                    _logger.LogWarning(ex, "Failed to flush last-used timestamp for an API token");
                }
            }
        }


        public int CountQuotaEligibleTokens(Guid ownerUserId)
        {
            if (!_tokenIdsByOwner.TryGetValue(ownerUserId, out var tokenIds))
                return 0;

            // One snapshot of both generations for the whole count, so every token is
            // judged against the same pair of values.
            var globalGeneration = GlobalRevocationGeneration;
            var ownerGeneration = GetOwnerRevocationGeneration(ownerUserId);

            var count = 0;

            // Direct enumeration of the concurrent set: .Keys would take every internal
            // lock and materialize a snapshot list just to be walked once.
            foreach (var entry in tokenIds)
                if (_tokensByTokenId.TryGetValue(entry.Key, out var token) &&
                    IsLive(token, globalGeneration, ownerGeneration))
                    count++;

            return count;
        }


        // Same liveness rule as CountQuotaEligibleTokens, judged across every owner at
        // once (see the interface doc): the count an emergency revoke-all reports in its
        // audit record. Owner generations of indexed tokens are always cached —
        // LoadGenerations fills them for every owner bucket, and every advance updates
        // the cache — so the per-token lookup never falls back to a stale zero here.
        // Unlike the per-owner count, owner generations are read PER ROW: a concurrent
        // owner-advance mid-walk can move one owner's rows to the new generation while
        // earlier rows were judged against the old one. Advisory-only metadata, so the
        // walk stays lock-free rather than snapshotting the whole owner map.
        public int CountQuotaEligibleTokensGlobally()
        {
            // One snapshot of the global generation for the whole count, so every token
            // is judged against the same value.
            var globalGeneration = GlobalRevocationGeneration;

            var count = 0;

            // Direct enumeration of the concurrent dictionary: .Values would take every
            // internal lock and materialize a snapshot list just to be walked once.
            foreach (var entry in _tokensByTokenId)
                if (IsLive(entry.Value, globalGeneration, GetOwnerRevocationGeneration(entry.Value.OwnerUserId)))
                    count++;

            return count;
        }


        // Reconciliation pass driven by the retention sweep (see the interface doc).
        // The whole invalidated-or-not decision — BOTH generations — is read fresh
        // under _stateLock per row: an enumeration snapshot can be stale by the time
        // the row is written, and the advance operations serialize on this same lock,
        // so under it the comparison is exact rather than advisory. A concurrent
        // personal revoke of the same row must not be overwritten with a coarser
        // stamp. Enumeration itself is direct (lock-free enumerator): .Values would
        // take every internal lock and materialize a snapshot list just to be walked
        // once — the pattern the rest of this file avoids.
        public int StampGenerationInvalidatedTokens(int limit)
        {
            if (limit <= 0)
                return 0;

            // Unproven generation state must never produce a durable revocation stamp.
            // The stamp is irreversible, and the reachable unhealthy shapes are exactly
            // the wrong input: a failed generation read leaves _globalGeneration at 0
            // (every loaded row would look invalidated), and a regressed counter puts
            // it BELOW rows at issue. Minting already refuses unproven generations for
            // the same reason; reconciliation defers until the state is healthy again.
            if (!IsGenerationStateHealthy)
            {
                _logger.LogWarning("Emergency-revoke reconciliation skipped: the revocation generation state is not healthy");
                return 0;
            }

            // One observation moment for the whole bounded batch — the stamp is the
            // sweep's clock, not the emergency revoke's (that instant lives in the
            // journal audit record).
            var observedAt = DateTime.UtcNow.Ticks;

            var stamped = 0;

            foreach (var entry in _tokensByTokenId)
            {
                if (stamped >= limit)
                    break;

                lock (_stateLock)
                {
                    // Fresh read: the enumerated candidate may have been revoked,
                    // removed or re-issued (rotate) since enumeration.
                    if (!_tokensByTokenId.TryGetValue(entry.Key, out var current))
                        continue;

                    if (current.RevokedAtUtc is not null)
                        continue;

                    // Only generation-invalidated rows: a row at the current generations
                    // is live, and stamping it would be a false revocation.
                    if (IsIssuedAtCurrentGenerations(current, GlobalRevocationGeneration,
                            GetOwnerRevocationGeneration(current.OwnerUserId)))
                        continue;

                    // TryPersistAndPublish logs its own write failure; the row simply
                    // stays unstamped and the next pass retries it.
                    if (TryPersistAndPublish(current with
                        {
                            RevokedAtUtc = observedAt,
                            RevokedBy = EmergencyRevokedBy,
                        }, out _))
                        stamped++;
                }
            }

            return stamped;
        }


        public void Dispose()
        {
            _lastUsedFlushTimer.Dispose();

            // Best-effort final flush so a clean shutdown does not drop the whole
            // pending window; entries that fail here are lost, like any flush failure.
            FlushPendingLastUsed();
        }


        // The one liveness rule, shared by authentication and quota counting (callers
        // snapshot the generations once and pass them in): unrevoked and issued
        // at exactly the current generations. TryUpdateNote/TryRevokeToken deliberately
        // do NOT gate on IsGenerationStateHealthy the way create/rotate do: a note edit
        // persisted onto an already-dead row grants nothing, and revoking must work
        // whenever the record is VISIBLE in the index. It is reachable per token only
        // then: after a failed boot scan the index is empty, every per-token revoke
        // reports false while the durable rows survive — the operator's lever in that
        // state is the emergency revoke (a generation advance), which bypasses the index
        // and acts durably.
        private static bool IsLive(ApiTokenEntity token, long globalGeneration, long ownerGeneration) =>
            token.RevokedAtUtc is null &&
            token.GlobalRevocationGenerationAtIssue == globalGeneration &&
            token.OwnerRevocationGenerationAtIssue == ownerGeneration;

        // True when the token rows were scanned successfully (individual corrupt records
        // are skipped, but the scan itself must succeed). False fails the whole index
        // closed: an unreadable token region is not a fresh install.
        private bool LoadTokens()
        {
            List<(string KeyTokenId, ApiTokenEntity Entity)> candidates;

            try
            {
                candidates = _databaseCore.GetAllApiTokens();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "API token rows are unreadable; all API tokens will fail authentication until the server is restarted");

                return false;
            }

            lock (_stateLock)
            {
                foreach (var (keyTokenId, candidate) in candidates)
                {
                    // A row stored under a key that disagrees with its payload TokenId is
                    // damaged storage: publishing it under the payload id would let every
                    // lifecycle write target ApiToken_<payload> while the stale
                    // ApiToken_<key> row is rescanned and re-published at each restart,
                    // silently undoing the revocation once per restart. Reject and name
                    // the offending key so retention can clear it.
                    if (candidate is not null && keyTokenId != candidate.TokenId)
                    {
                        _logger.LogWarning(
                            "Skipping API token row whose key {KeyTokenId} does not match its payload token id {PayloadTokenId} (entity {EntityId}); remove the row to clear this",
                            keyTokenId, candidate.TokenId, candidate.EntityId);

                        RememberOrphan(keyTokenId);

                        continue;
                    }

                    string problem = null;

                    if (!IsLoadable(candidate))
                    {
                        problem = "loadable-shape check failed";
                    }
                    else if (!candidate.Grants.IsEmpty)
                    {
                        // #1384: a row carrying grants is a pre-simplification record whose
                        // fine-granted power profile no longer exists. Loading it as a
                        // full owner mirror would WIDEN a deliberately narrow credential,
                        // so it fails closed instead — the token's holder re-mints under
                        // the simplified model. Same for a set expiry below.
                        problem = "pre-simplification record with grants";
                    }
                    else if (candidate.ExpiresAtUtc is not null)
                    {
                        problem = "pre-simplification record with an expiry";
                    }
                    else if (candidate.RestrictedAtUtc is not null)
                    {
                        // Unreachable through the old surface (a restricted record also
                        // carried grants), but the invariant is "pre-simplification rows
                        // fail closed": a restriction stamp is a pre-simplification
                        // signal, and nothing new ever writes one.
                        problem = "pre-simplification record with restriction stamps";
                    }

                    if (problem is not null)
                    {
                        // Fail closed: an unloadable record is simply never published to the
                        // authentication index and can never authenticate. The problem is
                        // named explicitly — that is what an operator can act on; a bare
                        // entity id is not.
                        _logger.LogWarning("Skipping unloadable API token record (entity {EntityId}, version {Version}): {Problem}",
                            candidate?.EntityId, candidate?.EntityVersion, problem);

                        RememberOrphan(keyTokenId);

                        continue;
                    }

                    // A duplicate EntityId would shadow the earlier record in
                    // _tokenIdByEntityId: a revoke-by-entity-id would then report success
                    // while the shadowed token keeps authenticating. Requires hand-edited
                    // or partially-restored storage — skip the later row, fail closed.
                    // Deliberately NOT registered as an orphan (unlike the branches
                    // above): which of the two rows is the legitimate one is unknowable
                    // here, and this row may be the newer restore — auto-deleting a
                    // credential row the manager never owned is riskier than leaking it.
                    // An operator clears it by hand; if the loaded twin is ever removed,
                    // a restart re-scans and loads this one.
                    if (_tokenIdByEntityId.ContainsKey(candidate.EntityId))
                    {
                        _logger.LogWarning("Skipping API token record with a duplicate entity id {EntityId} (token id {TokenId})",
                            candidate.EntityId, candidate.TokenId);

                        continue;
                    }

                    Publish(candidate);
                }

                MigratePreNameRows();
            }

            return true;
        }

        // Boot migration of the named model (#2246, ADR-0028). A row without the name
        // marker (NamedAtUtc null) is in the pre-name shape: its Name is the user's
        // free-text note and its Description is empty — unless the row has been through
        // the named model before and carries a note (see the loop: it is never
        // overwritten). The note moves to Description and the row is named "Token N",
        // N = 1.. per owner by creation order (ties by entity id)
        // over ALL the owner's rows — live and dead, migrated or not. Every row holds
        // a position, so the first migration of an owner numbers the rows the way a
        // later retry sees them too; nothing is ever renumbered — a migrated row
        // carries the marker and is never rewritten, so retention purging an older
        // row changes no existing name.
        //
        // The number is the position when nothing is in the way, and the first free
        // number from it otherwise: a generated name never collides with a name the
        // owner's rows already hold. That can happen on a retry — a row whose write
        // failed while an older row was since purged (positions moved), or a token
        // typed as "Token N" in the meantime — and uniqueness is an invariant the
        // create path enforces, not something the migration may quietly break.
        //
        // Persist-first like every mutation: a failed write leaves the row in its
        // pre-name shape both durably and in the index (it keeps authenticating — the
        // name is not a security field — and the usage registry refuses its
        // not-path-safe text as a tree segment until the next boot migrates it).
        //
        // Callers hold _stateLock: the rows are the freshly published index entries,
        // and no lifecycle mutation can interleave with the rewrite.
        private void MigratePreNameRows()
        {
            var hasPending = false;

            foreach (var entry in _tokensByTokenId)
                if (entry.Value.NamedAtUtc is null)
                {
                    hasPending = true;
                    break;
                }

            // Every boot after the first takes this exit: nothing to order, nothing written.
            if (!hasPending)
                return;

            var namedAt = DateTime.UtcNow.Ticks;
            var migrated = 0;
            var failed = 0;

            foreach (var ownerGroup in _tokensByTokenId.GroupBy(entry => entry.Value.OwnerUserId).OrderBy(group => group.Key))
            {
                var rows = ownerGroup.Select(entry => entry.Value)
                    .OrderBy(token => token.CreatedAtUtc).ThenBy(token => token.EntityId)
                    .ToList();

                // The names already held by the owner's named rows; the ones this pass
                // generates join it.
                var taken = new HashSet<string>(
                    rows.Where(row => row.NamedAtUtc is not null).Select(row => row.Name),
                    StringComparer.OrdinalIgnoreCase);

                var number = 0;

                foreach (var row in rows)
                {
                    // Every row of the owner holds a position, so the numbering of the
                    // rows still to migrate does not move when others succeed or fail.
                    number++;

                    if (row.NamedAtUtc is not null)
                        continue;

                    // The search for a free number walks its own counter: skipping
                    // the names the owner already holds must not shift the rows
                    // after the one that searched — each starts from its own position.
                    var candidate = number;
                    var name = $"Token {candidate}";

                    while (!taken.Add(name))
                        name = $"Token {++candidate}";

                    try
                    {
                        // A note already on the row is never overwritten. A pre-name row's
                        // Description is empty unless the row has been through the named
                        // model before: a note the owner saved while a failed write left
                        // the row unmigrated, or one kept through a rollback to a server
                        // that drops the marker from every row it rewrites. The note stays
                        // then, and the row's text is not carried into it — with a trace,
                        // for that text may be the owner's (#2247 review).
                        //
                        // Otherwise the old name is the note exactly as stored, never cut
                        // to the note bound: the profile controller — the only surface that
                        // ever wrote it — capped it at the same 200.
                        var keepsNote = !string.IsNullOrWhiteSpace(row.Description);

                        if (keepsNote)
                            _logger.LogWarning("API token name migration: entity {EntityId} already carries a note, which is kept; the row's text '{Text}' is not carried into it",
                                row.EntityId, row.Name);

                        var named = row with
                        {
                            Description = keepsNote ? row.Description : row.Name,
                            Name = name,
                            NamedAtUtc = namedAt,
                        };

                        _databaseCore.PutApiToken(named);
                        Publish(named);

                        migrated++;
                    }
                    catch (Exception e)
                    {
                        // The number stays taken: a sibling further down must not be
                        // given the name this row will take when its retry succeeds.
                        failed++;

                        _logger.LogError(e, "API token name migration failed for entity {EntityId}; the row keeps its pre-name shape and is retried at the next boot",
                            row.EntityId);
                    }
                }
            }

            if (failed == 0)
                _logger.LogInformation("API token name migration: {Migrated} rows named", migrated);
            else
                _logger.LogWarning("API token name migration: {Migrated} rows named, {Failed} failed", migrated, failed);
        }

        private bool LoadGenerations()
        {
            lock (_stateLock)
            {
                long globalGeneration;

                try
                {
                    globalGeneration = _databaseCore.GetGlobalRevocationGeneration();

                    // Direct enumeration of the owner map: .Keys would take every internal
                    // lock and materialize a snapshot list just to be walked once.
                    foreach (var owner in _tokenIdsByOwner)
                        _ownerGenerations[owner.Key] = _databaseCore.GetOwnerRevocationGeneration(owner.Key);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "API token revocation generation state is unreadable; all API tokens will fail authentication until the server is restarted");

                    return false;
                }

                Volatile.Write(ref _globalGeneration, globalGeneration);

                // Regressed state (a record issued at a generation newer than the authoritative
                // one) can only mean damaged generation storage — fail closed as well. ALL
                // offending records are logged, so an operator repairs in one pass instead of
                // restarting after each first offender.
                List<Guid> regressed = null;

                foreach (var token in _tokensByTokenId.Values)
                    if (token.GlobalRevocationGenerationAtIssue > globalGeneration ||
                        token.OwnerRevocationGenerationAtIssue > GetOwnerRevocationGeneration(token.OwnerUserId))
                        (regressed ??= []).Add(token.EntityId);

                if (regressed is not null)
                {
                    _logger.LogError("API token revocation generation state is regressed (token entities {EntityIds}); all API tokens will fail authentication until the server is restarted",
                        regressed);

                    return false;
                }
            }

            return true;
        }

        private static bool IsLoadable(ApiTokenEntity entity) =>
            entity is not null &&
            entity.EntityVersion == 1 &&
            entity.VersionByte == ApiTokenMaterial.CurrentVersionByte &&
            ApiTokenMaterial.IsValidTokenId(entity.TokenId) &&
            entity.Verifier is { Length: SHA256.HashSizeInBytes } &&
            entity.EntityId != Guid.Empty &&
            entity.OwnerUserId != Guid.Empty &&
            !entity.Grants.IsDefault; // a default (unset) Grants array means a damaged row

        private bool TryGetTrackedToken(Guid entityId, out ApiTokenEntity entity)
        {
            entity = GetEntityByEntityId(entityId);

            return entity is not null;
        }

        // Internal entity lookups stay entity-typed (lifecycle logic needs the full
        // record); everything public goes through the verifier-free projection.
        private ApiTokenEntity GetEntity(string tokenId) =>
            tokenId is not null && _tokensByTokenId.TryGetValue(tokenId, out var entity) ? entity : null;

        private ApiTokenEntity GetEntityByEntityId(Guid entityId) =>
            _tokenIdByEntityId.TryGetValue(entityId, out var tokenId) ? GetEntity(tokenId) : null;

        // The single place a durable record becomes a public result: everything the
        // entity carries except the stored verifier.
        private static ApiTokenInfo ToInfo(ApiTokenEntity entity) =>
            entity is null
                ? null
                : new()
                {
                    EntityVersion = entity.EntityVersion,
                    EntityId = entity.EntityId,
                    VersionByte = entity.VersionByte,
                    OwnerUserId = entity.OwnerUserId,
                    GlobalRevocationGenerationAtIssue = entity.GlobalRevocationGenerationAtIssue,
                    OwnerRevocationGenerationAtIssue = entity.OwnerRevocationGenerationAtIssue,
                    Name = entity.Name,
                    Note = entity.Description,
                    ReadOnly = entity.ReadOnly,
                    CreatedAtUtc = entity.CreatedAtUtc,
                    CreatedBy = entity.CreatedBy,
                    LastUsedAtUtc = entity.LastUsedAtUtc,
                    RotatedAtUtc = entity.RotatedAtUtc,
                    RotatedBy = entity.RotatedBy,
                    RotatedFromEntityId = entity.RotatedFromEntityId,
                    RevokedAtUtc = entity.RevokedAtUtc,
                    RevokedBy = entity.RevokedBy,
                    RevocationReason = entity.RevocationReason,
                };


        // Callers must hold _stateLock: the capture must be atomic with the mutation that
        // stamps or checks the values. Fails the Try* contract with false when a
        // generation row is unreadable — the failure must not escape as an exception.
        private bool TryCaptureGenerations(Guid ownerUserId, out long globalGeneration, out long ownerGeneration)
        {
            globalGeneration = 0;
            ownerGeneration = 0;

            try
            {
                globalGeneration = GlobalRevocationGeneration;
                ownerGeneration = GetOrLoadOwnerGeneration(ownerUserId);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "API token revocation generation state is unreadable; no token state was changed");

                return false;
            }

            return true;
        }


        // A record issued at exactly the current generations. Emergency revoke advances a
        // generation instead of writing RevokedAtUtc on every row, so a generation-invalidated
        // record is as dead as a revoked one — lifecycle operations must refuse it.
        private static bool IsIssuedAtCurrentGenerations(ApiTokenEntity token, long globalGeneration, long ownerGeneration) =>
            token.GlobalRevocationGenerationAtIssue == globalGeneration &&
            token.OwnerRevocationGenerationAtIssue == ownerGeneration;


        // Callers must hold _stateLock: the read-modify-write sequences this completes are
        // only atomic when the whole sequence runs under the lock.
        private bool TryPersistAndPublish(ApiTokenEntity entity, out ApiTokenInfo published)
        {
            published = null;

            try
            {
                _databaseCore.PutApiToken(entity);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "API token persistence failed for entity {EntityId}; the in-memory index is unchanged", entity.EntityId);

                return false;
            }

            Publish(entity);
            published = ToInfo(entity);

            return true;
        }

        // Registry bound for _orphanTokenIds: the cap keeps a damaged store from growing
        // the registry without limit; overflow is only logged (and re-observed on the
        // next boot, so nothing is lost permanently).
        private void RememberOrphan(string keyTokenId)
        {
            if (_orphanTokenIds.Count >= OrphanRegistryCapacity && !_orphanTokenIds.ContainsKey(keyTokenId))
            {
                _logger.LogWarning("API token orphan registry is full ({Capacity}); row {KeyTokenId} is logged but not tracked for retention this boot",
                    OrphanRegistryCapacity, keyTokenId);

                return;
            }

            _orphanTokenIds.TryAdd(keyTokenId, 0);
        }

        private void Publish(ApiTokenEntity entity)
        {
            _tokensByTokenId[entity.TokenId] = entity;
            _tokenIdByEntityId[entity.EntityId] = entity.TokenId;
            _tokenIdsByOwner.GetOrAdd(entity.OwnerUserId, static _ => new ConcurrentDictionary<string, byte>())
                .TryAdd(entity.TokenId, 0);
        }

        // Owners absent from the cache — no loadable records, e.g. because retention
        // removed them after an emergency revoke — still have a durable generation that
        // must be stamped on new tokens, not the missing-as-zero default. Read it once and
        // cache it. Only called under _stateLock, so a concurrent advance cannot interleave.
        private long GetOrLoadOwnerGeneration(Guid ownerUserId) =>
            _ownerGenerations.GetOrAdd(ownerUserId, static (id, database) => database.GetOwnerRevocationGeneration(id), _databaseCore);

        // Bounds and neutralizes free text before it is persisted or logged: control
        // characters (log forging, UI rendering) become spaces, unpaired surrogates are
        // replaced with U+FFFD, then the value is trimmed and truncated to the per-field
        // limit. Truncation backs off one char when the cut would split a surrogate pair,
        // and re-trims so the result never ends in the space of a replaced control char —
        // both keep the live entity identical to the JSON row it round-trips through
        // (System.Text.Json substitutes U+FFFD for ill-formed UTF-16). Input that
        // sanitizes to nothing (whitespace/control-only) normalizes to null, so "empty"
        // has exactly one persisted shape.
        private static string Sanitize(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
                return null;

            var chars = value.Trim().ToCharArray();

            for (var i = 0; i < chars.Length; i++)
            {
                var c = chars[i];

                if (char.IsControl(c))
                {
                    chars[i] = ' ';
                    continue;
                }

                // An unpaired surrogate is ill-formed UTF-16: only its replacement survives
                // the JSON round-trip, so replace it here and keep both sides identical.
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= chars.Length || !char.IsLowSurrogate(chars[i + 1]))
                        chars[i] = '�';
                }
                else if (char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(chars[i - 1])))
                {
                    chars[i] = '�';
                }
            }

            var sanitized = new string(chars).Trim();

            if (sanitized.Length == 0)
                return null;

            if (sanitized.Length <= maxLength)
                return sanitized;

            var cut = char.IsHighSurrogate(sanitized[maxLength - 1]) ? maxLength - 1 : maxLength;

            var truncated = sanitized[..cut].TrimEnd();

            return truncated.Length == 0 ? null : truncated;
        }
    }
}
