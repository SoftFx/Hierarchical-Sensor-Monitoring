# ADR-0025: The web principal is the stored user object — resolve by shape

**Status:** Accepted
**Date:** 2026-12-03
**Supersedes:** —

---

## Context

After cookie authentication, `UserProcessorMiddleware` replaces `HttpContext.User` with the stored HSM user resolved by `Identity.Name` (`IUserManager[...]`): every web controller downstream receives not the cookie principal but the `HSMServer.Model.Authentication.User` object itself — `BaseController.CurrentUser` requires that shape and throws `InvalidCastException` on anything else. The object carries no identity: it is built from `UserEntity` with no `ClaimsIdentity`, so `Identity.Name` is null on it. An API-token principal is never replaced and is never a `User` (ADR-0003's scheme isolation: the middleware passes any principal with an HsmApiToken identity through untouched).

The fact was first written down in ADR-0012's context (the `/logs-auth` gate resolved admin by shape, never `Identity.IsAuthenticated`, precisely because the stored `User` carries no identity) — but ADR-0012 is superseded (ADR-0015 removed the whole read path), and the shape contract outlives it: roles, product availability and the web UI's view models all live on the stored user object, and four active readers resolve a name or a flag off the principal.

#2001 exposed what an uninformed reader does: the journal's write-initiator helper `ChangeSetRecorder.InitiatorOf` read `Identity.Name` alone, found none on the stored user (the object the middleware leaves behind — the shape every web write arrives in), and journaled every web write of the rollbackable kinds — and every web rollback — as `User (api-token)`; the service-seam suites' hand-rolled cookie principals kept it green until manual QA saw the wrong author in the journal.

## Decision

Every reader that needs a name or a flag off the web principal resolves by SHAPE — `principal is User` / `principal as User` — and reads the object. `Identity.Name` is read only on a principal the middleware did NOT replace (no middleware in front of the service — the shape the service-seam test suites use). A token principal is resolved through its owner claim (#1384: the token acts as its owner). The principal's form is load-bearing and is not changed: replacing or wrapping it would break `BaseController.CurrentUser`'s throw contract, the token pass-through, and every shape-based gate.

## Consequences

- The shape test is duplicated inline at every reader, with a comment cross-reference to this ADR — accepted; no shared `StoredUserOf` resolver. The readers read different things (the whole user, `Name`, `IsAdmin`) with different fallback semantics; the common part is a one-line type test. `ChangeSetRecorder.InitiatorOf` remains the single resolver of journal authors wherever the principal is opaque (every ManagementApi service delegates to it).
- Readers today: `BaseController.CurrentUser`, `ConfigurationController.GetUserName`, `JournalAdministrationService.PrincipalIsAdmin`, `ChangeSetRecorder.InitiatorOf`.
- A reader that ignores the rule and reads `Identity.Name` off a replaced principal silently gets null — #2001 was born exactly this way.
- Latent drift sites: `SensorMuteAdministrationService.InitiatorOf` and `ProductAdministrationService.InitiatorOf` resolve the token owner only and are correct because their controllers are bearer-only (they never see a stored `User`); a #1588-style rewire of the web mute/product-create modals onto those services would journal `api-token` again — tracked in #2021.

## Alternatives Considered

- Fix the middleware to leave a name-carrying principal (wrap the stored user in a `ClaimsIdentity` with the login name): breaks `BaseController.CurrentUser`'s throw contract, risks the token pass-through, and re-opens every `Identity`-based check — the exact confusion the shape-based gates were written to avoid.
- A shared `StoredUserOf(principal)` resolver: over-abstraction — three call sites of four with different fallback semantics; the repo's pattern is thin local wrappers around one resolver per concern, which `ChangeSetRecorder.InitiatorOf` already is for journal authors.
- Leave the fact in superseded ADR-0012's context and reference it from comments: a superseded ADR about a removed feature is not a live home for an active cross-cutting contract — readers chasing the reference must reverse-engineer the relevance.

## References

- #2001 (the journal-author fix that exposed the rule), #2021 (the drift follow-up)
- ADR-0003 (scheme isolation), ADR-0005 (owner mirror), ADR-0012 (the fact's first home; superseded)
- `aicontext/features/server/journal/feature.md` (#2001 bullet), `aicontext/features/server/api-tokens/feature.md` (principal-replacement skip)