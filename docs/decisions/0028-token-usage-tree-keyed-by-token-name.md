# ADR-0028: The token usage tree is keyed by owner login + token name; the name is permanent and unique per owner

**Status:** Accepted
**Date:** 2026-12-30
**Supersedes:** ADR-0006

---

## Context

ADR-0006 keyed a token's usage sensors by `<owner-login>/<token-EntityId>` because the token name was non-unique and mutable. The price is an opaque GUID in the operator's tree and a "Monitoring id" line in the profile that every operator correlates by hand. The product wants tokens readable: a name that is unique per owner, permanent, and the only identity the UI shows.

## Decision

- Every API token has a **name**: required at creation, unique among the owner's live tokens (trimmed, case-insensitive), **permanent** — fixed like the read-only flag; changing it means revoke + create.
- The usage sensors live under `API tokens/By owner/<owner-login>/<token name>/…`; the EntityId leaves the UI. The name must be placeable there — no `/`, `\` or leading dot: a name the server could not place would be a token whose usage is never recorded.
- The former "note" becomes a separate optional editable field.
- The usage node belongs to the slot `(owner, name)`: rotation keeps it; a name freed by revoke may be reused at once and revives the slot.
- Existing tokens get `Token N` names at migration; their old note moves to the note field.

## Consequences

- ADR-0006's second reason (a rename orphans history) is removed by construction: there is no rename.
- Rotation no longer orphans the usage subtree.
- A reused name continues in the same subtree, as spelled; the slot's history is shared by its incarnations. The model compares names case-insensitively, the tree keys a slot by its spelling: a name re-created in another case is a new subtree, and the old spelling's slot retires.
- The login is spelled as one tree segment, and a login the spelling rewrites carries a tag of its owner (`john doe` → `john_doe~1a2b3c4d5e6f`): two owners whose logins spell alike never share a token's subtree. Without the tag the migration's `Token 1..N` would have collided them at once, summing their usage under one of the logins (#2247 review).
- The name is disclosed to everyone who can read the self-monitoring product, like the owner login.
- Pre-upgrade `<EntityId>` subtrees retire through SelfDestroy after the upgrade.
- Slot revival is load-bearing: the collector never un-registers a stopped path.

## Alternatives Considered

- Name as the key with rename allowed: needs a rename hook and orphans history on every rename.
- Keep EntityId in the path: the tree keeps showing GUIDs.
- Name reserved while the dead row exists (≤30 days): blocks the "revoke + create" flow for changing a token's rights.
- Copy the old note into the name: every old token shows the same text twice.
- `EntityVersion = 2` for migrated rows: a rollback to an older server would skip every row.

## References

- #2246, ADR-0005, ADR-0006 (superseded)
- `aicontext/features/server/api-tokens/feature.md`, `aicontext/features/server/token-usage-monitoring/feature.md`
