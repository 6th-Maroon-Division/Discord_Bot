# Website contract corrections requested

Current local review (2026-12-19): the website and bot implement the corrections
below in protocol version 2. See [execution protocol and rollout](execution-protocol.md)
and `PLAN.md` for current behavior and safety limits. The remainder is the original
snapshot review, preserved as historical context. Deployment and live acceptance
are unverified; unresolved pre-protocol writes block bot startup.

These findings come from the supplied working-tree source and route/service tests, not a production probe. No website files have been changed. Please correct and document these behaviors in the website repository/OpenAPI before treating production acceptance as complete.

## General command authorization during lease renewal

`website-reference/lib/api/discord/commands.ts::claim` rechecks the requesting user's grants. `renewLease` only updates a running row matching token, generation, credential and unexpired lease; it does not recheck the requester, current action permissions or state guards. `complete` also does not recheck the requester. `tests/api/discord-commands.test.ts` tests revoked grants at claim time and malformed lease fields, but does not establish revocation handling during renewal.

A claim can therefore keep renewing while the staff member's action permissions have been revoked. This prevents the bot from establishing the required ongoing authorization for long retries using the published protocol. The bot preserves claims, renews/cancels on refusal and bulk `/targets` revalidates authority, but a successful general renewal is not proof of reauthorized staff access.

Requested correction: make general renewal transactional and apply the original command's current authorization and state guards, cancelling/refusing stale work. Test revocation while waiting, lease refusal, join configuration/ban changes and announcement supersession. The existing lease path/request can remain; specify the corrected semantics explicitly. Do not add a bot-local authorization bypass.

## Authoritative pending-release fence for automatic punishment

`lib/api/discord/moderation.ts::release` queues a release command but does not change the case status until successful command completion. Case detail does not expose a pending-release identity/version. The public command-history DTO deliberately omits payloads, so the bot cannot associate an unclaimed pending release with its case by reading history. `caseUpdate` forbids applying punishment after `releasedAt` exists but cannot undo an already-sent Discord timeout. The supplied tests demonstrate queueing and local/website receipt guards, not a linearizable cross-service release fence.

The executor persists a fence before clearing a claimed release, prioritizes claimed releases, checks current case state, reconciles uncertain timeouts without extending expiry and permits cleanup-only reports after release. A release queued or executed by another process between the final case read and a delayed Discord request remains an unverified race; there is no exactly-once remote transaction.

Requested correction: define and expose a punishment/release version or equivalent authoritative execution fence, including pending releases, and reject stale punishment execution/retry authorization. Specify the safe handoff/reconciliation rule and test delayed timeout execution concurrent with release. Update the case/command schemas before the bot uses any new field. Do not infer hidden command payloads or fabricate an endpoint.

## Preference-controlled channel destinations and event semantics

`lib/discord/config.ts::CONFIG_FIELDS` has an announcement channel, welcome channel, honeypot channel and staff log. It has no training or promotion notification destination. `lib/notification-preferences.ts` enables channel mentions as a separate method but does not define routing. Reusing a welcome/moderation log destination for these notifications would invent policy.

The bot checks both preference dimensions and training-request subscriptions, supports ORBAT notifications in the explicitly saved announcement channel, and withholds training/promotion channel mentions without a supplied destination. DMs use actual linked members/current session attendees. The current website source emits `training.scheduled`, `training.updated`, `training.cancelled` and `training.reminder_due`. The bot checks current session state before delivery. The cancellation route clears request links, so the original request subscription cannot be checked after cancellation. Attendee modification times only approximate the cancellation roster. For an exact recipient list and per-request opt-outs on cancellation, the website would need to retain or expose the pre-cancellation recipients and request associations.

Requested correction: confirm whether these channel mention methods are in scope for this release. If they are, add website-owned routing and document exact producer events/recipients. Otherwise explicitly declare them unavailable. Do not interpret `dmEnabled=true` as enabling message types or broadcast training events to every linked account.

## Reviewed retries for exhausted autonomous moderation/cleanup

The website queues explicit join retries and command retries, but its command-kind enum has no automatic timeout/ban or cleanup retry action. A failed moderation case can be reported with `status:'failed'`, but the supplied case routes do not define an authorized reviewed reexecution of its autonomous punishment. Generic command retry cannot apply to a case that had no command.

The executor bounds attempts and retains uncertain/failed work; it does not silently reset punishment budgets or replay a released timeout. It can continue separately bounded cleanup after release. Operator state inspection is diagnostic, not permission to invent a website action or fabricate success.

Requested correction: define website-authorized staff retry semantics for failed autonomous work, with stable identity, current exemptions/configuration, original cleanup window and release fences. Add the selected contract and authorization tests to OpenAPI/source. Until then, exhausted work remains visibly failed and cannot be advertised as fully retryable through website controls.

## Availability mutation receipt behavior

The signup adapter uses actor-scoped server idempotency receipts. The availability adapter forwards the same stable interaction header, but `lib/api/signups.ts::availability` does not consume it or use an expected note version. A lost response followed by blindly replaying PATCH could overwrite a later website note. The bot reconciles uncertain availability against the current private note and stops if it cannot prove the intended state, rather than replaying a stale change.

Requested correction: define receipt replay/version behavior for availability mutations, including clear-after-delete and duplicate delivery concurrent with a newer note. Preserve linked-member authorization and the existing timing/validation rules. The executor must not claim the header alone supplies server idempotency.

## Smaller specification/schema differences

- `DiscordSettings` in OpenAPI does not carry all of `parseSettings`' snowflake/URL/color/cross-field constraints. The bot supplements them using the supplied service rules. Please keep the schema aligned so generated clients reject the same invalid settings.
- `DiscordMember.username` is non-nullable in OpenAPI, while the source selects a potentially nullable website username. The bot rejects a response incompatible with its typed contract; please confirm the database invariant or amend the schema and define accepted-name behavior when absent.
- Website configuration checks active rank roles against menu entries, but not automatic default-role assignments. The bot refuses to assign an active managed rank role as a default role. Please reject that overlap consistently in website configuration validation.

None of these observations proves that the live website has the same implementation. Deployment/schema probes and the authorized test-guild exercises must verify the actual environment.
