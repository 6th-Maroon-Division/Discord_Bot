# Discord protocol version 2

This protocol is implemented in the local website and bot trees. It has not been
deployed or accepted against a live Discord guild.

## Punishment and early release

A case has an `executionVersion`, a durable `releaseRequestedAt` fence and an
`executionPending` flag. Execution credentials are stored separately and never
returned to ordinary moderation readers.

Before a punishment, the bot calls `POST /api/discord/cases/{id}/execution` with
`action: reserve`, a stable request key, the observed case version, current
configuration revision and freshly fetched member roles. The website checks the
current honeypot policy and classification in a serializable transaction. A new
reservation returns a token and `replay: false`, permitting one dispatch. A replay
returns `replay: true` and never authorizes another dispatch. Tokens belong to the
bot credential that reserved the execution.

The bot persists the token before dispatch and persists the intended timeout
expiry before sending the Discord request. An applied punishment is reported
through the case PATCH using `executionToken` and, for timeouts, the original
`appliedAt` and `timeoutUntil`. A definite rejection can use `action: settle` to
record that no effect occurred. A timeout, lost response, cancelled request or
absent effect on a single read is not proof of rejection. The bot reconciles
uncertain effects without repeating them; bounded backoff continues read-only
reconciliation rather than resetting punishment attempts.

Queuing an early release atomically sets `releaseRequestedAt` and advances the
case version. New punishment reservations are refused. The release worker must
present its live command claim to the execution endpoint using `action: release`.
The endpoint refuses while a punishment reservation is unresolved. Successful
command completion checks the same fence before recording `releasedAt`.

Reservations do not expire. A stalled or unprovable request deliberately blocks
release and reviewed punishment retries. The moderation page shows that state.
Do not clear reservations, delete recovery state, rotate the owning API credential
or infer safety from elapsed time to unblock work. Only a positively reconciled
outcome or a known definite rejection can resolve the operation. This protocol
orders website authorizations and observed outcomes; it does not make Discord and
the website a distributed transaction.

## Reviewed retries

`POST /api/discord/cases/{id}/retry` requires a staff session with both
`discord:configure` and `discord:retry`; bot credentials cannot create their own
review. The request names `action: punishment | cleanup`, the reviewed case
`version` and a stable `requestKey`. Stale reviews, unresolved executions and
active duplicate reviews return 409.

Punishment retries require an unreleased failed case. Queuing advances its version
but leaves it failed, so autonomous reconciliation cannot dispatch it. Only a live
`moderation.retry` claim can reserve the retry, with current staff authorization,
configuration and fresh member classification checked again. A configuration or
classification change does not escalate the original punishment automatically.

`cleanup.retry` can follow release. It preserves the original trigger time minus
30 minutes, existing evidence receipts and source-before-delete requirements. It
never changes punishment or release state. Each reviewed command has the usual
bounded retry budget. Generic command retry is refused for these two actions;
after failure, staff review the case again through the dedicated controls.

## Notifications and names

`trainingNotificationChannelId` and `promotionNotificationChannelId` are optional,
website-owned destinations. Empty values disable those channel methods. Every
send still requires the member's message-type preference and delivery-method
preference; request-specific training subscriptions are checked independently.
Only the intended member is allowed in a channel notification's mention list.

Cancellation events retain an immutable `recipients` array containing the
pre-cancellation active attendees' `userId` and nullable `trainingRequestId`.
Clearing an attendee's request link no longer loses the subscription identity.
The bot rechecks current preferences and subscription access at delivery time.
Legacy cancellation events without a snapshot do not use timestamp guesses.

A linked member's `username` may be null. Rank synchronization continues, while
nickname changes and importing a Discord nickname are skipped until the website
has an accepted base name. No placeholder name is invented.

## Contract generation and rollout

The website advertises configuration `schemaVersion: 2`; the updated bot accepts
version 2. Old cached policy is preserved but requires a fresh version-2 snapshot
before use. The bot refuses startup if a pre-protocol journal contains an
executing/uncertain punishment without an execution token, before any release
worker can run. Such legacy work needs operator investigation; it is not replayed
or silently migrated.

Prepare a coordinated rollout with all old bot instances stopped and outstanding
legacy writes resolved. Retain the protected recovery journal. Apply migration
`20261219130000_discord_execution_fence`, generate Prisma, and deploy the website
and matching bot together. Do not mix versions or remove recovery work to bypass
a startup failure. Configure destinations explicitly, then run read-only preflight
and the authorized test-guild acceptance scenarios. No rollout was performed here.

Generate structural settings rules from the website form metadata:

```sh
node --import tsx scripts/export-discord-settings.ts
python3 scripts/sync-discord-contracts.py --bot /path/to/Discord_Bot
python3 /path/to/Discord_Bot/tools/generate_contracts.py
```

The bot uses `contracts/openapi.yaml`; the October handoff remains historical.
Both services run the shared `contracts/discord-settings-cases.json` fixtures for
semantic rules that JSON Schema cannot express, such as role relationships and
freshness versus polling. Structural schemas and semantic validation are distinct;
passing only the generated schema is not complete settings validation.
