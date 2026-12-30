using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace HSMDatabase.AccessManager.DatabaseEntities
{
    // Durable record of a personal API token (hsm_pat_v1_*). Persists only the irreversible
    // domain-separated SHA-256 verifier; the secret exists exactly once, in the create/rotate
    // response. Identity: EntityId is stable and used by lifecycle routes, TokenId is the
    // public 128-bit authentication lookup key. Dates are UTC ticks, following AccessKeyEntity.
    public sealed record ApiTokenEntity
    {
        // Current serialization shape version. Records with a higher version must be
        // skipped (fail closed) until an upgrade path exists.
        public int EntityVersion { get; init; } = 1;

        public Guid EntityId { get; init; }

        // Exactly 22 canonical unpadded Base64URL characters.
        public string TokenId { get; init; }

        // 0x01 for the hsm_pat_v1_ token/verifier format.
        public byte VersionByte { get; init; }

        // 32-byte SHA-256 verifier; never the secret or any reversible material. Records
        // are shared with the live authentication index — never mutate in place.
        public byte[] Verifier { get; init; }

        public Guid OwnerUserId { get; init; }

        public long GlobalRevocationGenerationAtIssue { get; init; }

        public long OwnerRevocationGenerationAtIssue { get; init; }

        // The token's permanent name (#2246): required at creation, unique among the
        // owner's live tokens, never changed — the usage tree is keyed by it. Rotated
        // over as-is. Before the named model this field held the user's free-text note;
        // the boot migration moves that text to Description and names the row "Token N".
        public string Name { get; init; }

        // When the permanent name was given: at creation, at rotation (carried with the
        // name) or by the boot migration of a pre-name row. Null marks a row whose Name
        // is still the pre-name note — the migration persists-first and retries such a
        // row at the next boot. Deliberately a new property and not an EntityVersion
        // bump: an older server skips higher-version rows, so a rollback would kill
        // every token.
        public long? NamedAtUtc { get; init; }

        // The optional, editable note (#2246), stored in the field the pre-#1384
        // fine-grained model used for a description. The loader never rejected a value
        // here, so the old server reads named rows and shows their note as the name.
        public string Description { get; init; }

        // Dormant fields of the pre-#1384 fine-grained model, kept in the serialization
        // shape but always written empty: a record loaded with a non-empty Grants list or
        // a set ExpiresAtUtc is a pre-simplification row and fails closed at load
        // (ApiTokenManager.LoadTokens). The restriction stamps were part of the same
        // surface and stay empty too.

        public ImmutableArray<ApiTokenGrantEntity> Grants { get; init; }

        public long? RestrictedAtUtc { get; init; }

        public string RestrictedBy { get; init; }

        public long? ExpiresAtUtc { get; init; }

        // The token's power since #1384: full mirror of the owner's rights (read
        // everywhere the owner reads), minus every write operation when true. Fixed at
        // creation; rotation carries it as-is. Records written before the field existed
        // deserialize it as false, but those rows carry grants and never load.
        public bool ReadOnly { get; init; }

        public long CreatedAtUtc { get; init; }

        // Who minted the credential; survives rotation (the rotating actor is RotatedBy).
        public string CreatedBy { get; init; }

        public long? LastUsedAtUtc { get; init; }

        public long? RotatedAtUtc { get; init; }

        public string RotatedBy { get; init; }

        public Guid? RotatedFromEntityId { get; init; }

        public long? RevokedAtUtc { get; init; }

        public string RevokedBy { get; init; }

        public string RevocationReason { get; init; }
    }
}
