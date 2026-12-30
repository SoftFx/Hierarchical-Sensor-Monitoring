using System;

namespace HSMServer.Authentication
{
    // Read model returned by every manager query and lifecycle result: the durable
    // ApiTokenEntity minus the stored verifier. The verifier is credential material —
    // this projection makes it structurally impossible for a management controller to
    // serialize it into an HTTP response through a careless Ok(...). Mapping happens
    // inside ApiTokenManager only; the entity itself never crosses the manager boundary.
    public sealed record ApiTokenInfo
    {
        public int EntityVersion { get; init; }

        public Guid EntityId { get; init; }

        // Deliberately no TokenId: it is the public half of the credential and the
        // authentication lookup key — lifecycle and list responses expose EntityId only
        // (the glossary invariant). A caller that holds the credential can derive it with
        // ApiTokenMaterial.TokenIdOf; nobody else needs it.
        public byte VersionByte { get; init; }

        public Guid OwnerUserId { get; init; }

        public long GlobalRevocationGenerationAtIssue { get; init; }

        public long OwnerRevocationGenerationAtIssue { get; init; }

        // The permanent name (#2246): unique among the owner's live tokens, fixed at
        // creation, carried by rotation — the usage tree is keyed by it.
        public string Name { get; init; }

        // The optional editable note; what the profile's "Edit note" changes. Null = none.
        public string Note { get; init; }

        // The token's power: full mirror of the owner's rights, minus every write
        // operation when true. Fixed at creation (#1384); rotation carries it as-is.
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
