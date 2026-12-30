# Feature tests: Token usage monitoring

> Owner: server | Last reviewed: 2026-12-30 | Canonical: yes

## Unit — `src/tests/HSMServer.Core.Tests/Middleware/ApiTokenUsageMiddlewareTests.cs`

The measurement middleware against a mocked `IApiTokenUsageGate` (the sensors registry lives inside the booted collector and is not unit-constructible):

- `TokenRequest_OnApiV1_AttributesToTheToken` — login + owner id + the token's permanent NAME (#2246), REST channel, no MCP, no failure.
- `TokenIdentity_MaterializingDuringNext_AttributesToTheToken` — the REAL pipeline shape (#1402 review blocker pin): HsmApiToken is not the default scheme, the principal appears inside `next` (AuthorizationMiddleware replaces `context.User`); the observation-time resolution must see it.
- `TokenRequest_OnMcp_UsesTheMcpChannel`.
- `McpPath_BeyondTheEndpoint_IsNotMeasured` — `/mcp` is the exact endpoint, not the prefix (the bearer guard's semantics); `/mcp/other` passes through uncounted.
- `TokenRequest_PathIsCaseInsensitiveForTheChannel` — `/MCP` counts as MCP, agreeing with endpoint routing.
- `TokenRequest_EveryStatusCodeCounts` — a 404 response still attributes (403/404/409 are work).
- `NoToken_401_CountsAuthenticationFailureOnly`.
- `CookiePrincipal_200_NothingCounted` — the cookie-only token-lifecycle family is neither usage nor failure.
- `CookieFamily_401_NotATokenAuthFailure` — the reserved family's cookie 401s never tick the aggregate counter.
- `TokenIdentity_With401_AttributesUsage_NoAuthFailureTick` — a resolved identity with a 401 is still usage; the aggregate counter is for tokenLESS failures only.
- `PurgedMidRequest_NoAttributionNoFailure` — the retention-purge race (`TryGetTokenName` finds no record) attributes nothing.
- `OwnerDeletedMidRequest_NoAttributionNoFailure` / `MalformedOwnerClaim_...` / `AuthenticatedIdentityWithoutTokenIdClaim_...` — the shouldn't-happen resolution failures (#1403 review): no attribution, no failure tick; each also leaves a throttled warn the unit suite cannot assert (NLog), so the behavioral pin is silence.
- `MonitoringDisabled_PassesThroughUncounted` — the Enabled gate.
- `UnmeasuredPath_PassesThroughUncounted`.
- `SensorThrow_NeverBreaksTheRequest` — the never-break contract.
- `NextThrows_ExceptionPropagatesAndStillAttributed` — the finally contract's other half: a throwing `next` is still attributed, and the ORIGINAL exception propagates unchanged.
- `SanitizeLogin` theory — separators collapse, whitespace trims, a missing name stays one `_` segment, and the all-dots forms (`.`, `..`, creatable logins under the unanchored username regex) collapse whole; the tree stays one level per intended level.
- `LoginSegment_ARewrittenLoginCarriesItsOwnersTag` theory / `LoginSegment_AlikeSpelledLoginsAreToldApartByTheTag_AndAKeptLoginCannotForgeOne` — #2247 review: the sanitizer is lossy and a slot is keyed by segment + name, so two owners whose logins spell alike with tokens named alike ("Token 1" after the boot migration) would share one subtree. A rewritten login carries a tag of its owner (48 bits of the id in hex, `ops user` → `ops_user~1a2b3c4d5e6f`; the all-dots forms and a missing name too), a kept-whole login stays bare; same letters under another owner spell another segment, and a login that itself contains `~` is rewritten, so it can never land on another owner's tagged segment.

`ManagementPipelineOrderTests` pins the middleware between `UseAuthentication` and `UseAuthorization` — the position is load-bearing (401 visibility).

## Unit — `src/tests/HSMServer.Core.Tests/BackgroundServices/ApiTokenUsageSensorsTests.cs`

The eviction-and-revival state machine against a mocked `IDataCollector` (the created sensor doubles carry the collector's `ISensor` — `InitAsync`/`StartAsync` for the revival, `StopAsync` for the flushing stop — AND `IDisposable` for the anti-resurrection re-stop, exactly like the concrete monitoring sensors, so every branch is exercised):

- `AddRestRequest_BuildsThePathUnderTheOwnersLoginAndTheTokensName` — the path is `API tokens/By owner/<login>/<name>/REST/Request rate`: the name is the tree key, no GUID anywhere (#2246).
- `RevokedName_TakenByANewToken_LandsOnLiveSensorsUnderTheSamePath` — the acceptance pin of #2246: evict "ci", then a request for "ci" again → the SAME instances are re-initialized (`InitAsync` once each), the value reaches them, no sensor is ever created a second time on the occupied path (`Create*` exactly once per path), and the following live sweeps neither re-stop nor re-evict the revived slot.
- `RotatedToken_KeepsTheNode_NoRecreationNoRevival` — rotation is a fresh credential under the same name: the replacement's requests (REST and MCP) find the slot alive and add to it — one creation per path, no `InitAsync`, no stop, so the node and its history are the rotated token's.
- `Revival_IsRefusedWhileTheCollectorIsStoppingOrStarting_TheFirstRequestAfterTheRestartRevives` — `SuspendRevival` (the wrapper's Stop) closes the window in which the collector's own Stop/Start sweep touches the same instances: a request for the tombstoned slot is dropped, the sweep's re-stop still runs, and the first request after `ResumeRevival` (the wrapper's Start) revives the slot.
- `Revival_WhileSuspendedFromTheStart_IsRefusedUntilResumed` — the registry is born suspended: nothing re-initializes sensors around a collector that has not started yet.
- `RevivedSlot_NoLiveToken_IsEvictedAgainByTheNextSweep` — the straggler (a request of the token that died, still in flight): it revives the slot, the next sweep finds no live token and tombstones it again (one flush per eviction, the re-stops accumulate).
- `AlikeSpelledLogins_GetSubtreesOfTheirOwn_EachKeptWhileItsOwnTokenIsLive` — #2247 review: "a b" and "a_b" spell one segment and after the migration every owner holds a "Token 1"; the rewritten login carries its owner's tag, so each owner's slot is their own subtree, and the sweep evicts one owner's subtree without touching the other's.
- `OwnersWhoseTagsCoincide_ShareASlot_KeptWhileAnyOfThemIsLive` — the tag is 48 bits: two owners whose tags coincide and whose logins spell alike share a segment, and so a slot — exactly as they share a path (one node per path is a correctness requirement); the sweep asks the predicate per remembered owner and keeps the slot while ANY is live, evicts when none is.
- `RevokedCI_CreatedCi_OpensASiblingSubtree_AndTheOldSpellingRetires` — the model treats `CI` and `ci` as one name, the tree keys by the spelling: the re-created name opens a second subtree, and a sweep comparing spellings exactly retires the `CI` one while `ci` stays.
- `Evict_EveryLaterSweep_RestopsTheTombstonedSensors` — the anti-resurrection contract with the flush split pinned explicitly: the eviction's own stop is EXACTLY ONE `StopAsync` (the partial-bar flush), every later sweep's re-stop goes through `Dispose` (the node's terminal `_disposed` guard must not gate the sweep's stop).
- `UnsafeName_IsRefused_NoNodeNoSensors` — a name that is not placeable in the tree (a row awaiting its boot migration; a backslash, which the server would refuse) never becomes a path segment: no node, no sensors, on either channel.
- `SingleChannelToken_EvictsCleanly_OnlyTheUsedChannelHasSensors` — a REST-only slot's never-used MCP pair must not fire the not-stoppable diagnostic on any sweep (same StopAsync/Dispose split).
- `LiveSlot_IsNeverEvicted` (neither stop shape, nor a revival, fires).
- `ANewSlot_RemembersItsCreatorBeforeItsFirstValue_ASweepInBetweenKeepsIt` — #2247 review: a slot is registered before its first value is added, and the sweep decides from the owners the node remembers — the creating owner is seeded at construction, so a sweep in that window asks about it and keeps the slot (before: nobody to ask, a brand-new slot of a live token evicted, its first value dropped, the slot revived on the next request). `NodeFor` is internal for exactly this window.
- `ANewSlot_OfADeadOwner_IsEvicted_ThePendingValueIsRefused_TheNextRequestRevives` — the other side of the window: with no live token the new slot IS evicted, the pending value is refused (the caller's once-per-slot trace), and the next request revives the slot whose sensors were never created — fresh instances, no re-initialization.
- `ResetLiveNodes_ClearsWithoutTombstoning_TheSlotRebuilds` — the collector-restart heal: the reset clears the LIVE nodes without tombstoning, so every slot rebuilds with fresh sensor instances on its next request, and no revival runs on the restart path.
- `ResetLiveNodes_LeavesTombstonesAlone` — a tombstone survives the restart; only a request for the name brings it back.

`TokenUsageLivenessTests` — the composed eviction predicate: `LiveNameWithDeletedOwner_IsDead` (owner deletion invalidates the credential without touching the row — liveness of the name alone would keep the subtree immortal), `LiveNameWithExistingOwner_IsLive`, `NameHeldByNoLiveToken_IsDead_EvenWithAnExistingOwner` (revoked, rotated away or invalidated — the row may still exist), `TheSweepAsksWithTheExactSpelling_ACaseVariantDoesNotKeepTheOldSlotAlive` (the sweep passes `StringComparison.Ordinal`, never the model's case-insensitive comparison — the slot `CI` is not kept alive by a token `ci`), and `UnhealthyGenerationState_TheSweepAbstains_EvenForDeadSlots` (an unproven global boot state is not per-slot death; the manager's rule is not even asked).

## Not covered (deliberate)

- The real collector's storage/dedup behaviour (occupied paths, restart re-initialization, the idempotence of `InitAsync`/`StartAsync` on a live instance) — the unit suite pins the registry's side of the contract with doubles; the collector side is its own library's tests plus a running server.
- E2E: a live request producing a visible subtree, and the pre-upgrade `…/<EntityId>/…` subtrees retiring through SelfDestroy — a Playwright/manual check for the acceptance walkthrough; no local harness boots the collector + server together today.
