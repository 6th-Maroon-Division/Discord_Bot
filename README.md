# 6MD Discord bot

Separate .NET 10 executor for the website-owned Discord integration. This repository now contains an executable gateway bot, website and Discord adapters, a persistent execution journal, domain coordinators, fake-adapter tests and deployment files. It does not require a website database connection or an inbound HTTP server.

**Integration candidate, not a production acceptance sign-off.** The website packet is a working-tree snapshot. Live website deployment and Discord behavior have not been verified. Resolve the concrete website contract gaps in [contract corrections](docs/contract-corrections.md) and follow the [test-guild procedure](docs/test-guild.md) before production use. See the item-by-item [acceptance report](ACCEPTANCE_CHECKLIST.md).

The current local implementation uses protocol version 2, including execution
reservations for release ordering, reviewed moderation/cleanup retries, explicit
training/promotion notification destinations and cancellation recipient snapshots.
See [protocol and rollout](docs/execution-protocol.md). Coordinate the website
migration and bot upgrade; local tests do not establish live acceptance.

## Build and verify

The SDK is pinned to `10.0.100` in `global.json`. Discord.Net.WebSocket is pinned to `3.20.1`, with both project dependency graphs in `packages.lock.json`. The adapter compiles against the package's `net10.0` assemblies. Build artifacts and restore caches are disposable; recovery state is not.

```sh
dotnet restore SixMd.Bot.sln --locked-mode
dotnet build SixMd.Bot.sln -c Release --no-restore -m:1
dotnet run --project tests/SixMd.Bot.Tests -c Release --no-build
python3 -m pip install -r tools/requirements.txt
python3 -W ignore::DeprecationWarning tools/check_contracts.py
```

The tests use an executable assertion runner without an extra test framework dependency. **Run `dotnet run` as above; `dotnet test` is not the test entry point.** The Python check validates the outbound fake-adapter requests produced by those tests against the unmodified handoff OpenAPI. `tools/verify.sh` runs the sequence. SDK solution builds use one MSBuild node to avoid this environment's multiprocess build restriction.

Generated DTOs come from `contracts/openapi.yaml`; `tools/generate_contracts.py` regenerates them. The embedded `config-schema.json` preserves the configuration constraints from that contract. Additional validation matches the supplied website service's snowflake, URL, color, role overlap and retry constraints. Required/missing/unknown DTO fields fail closed.

## Bootstrap

Copy `bootstrap.env.example` to a secret file outside source control and replace the four placeholders:

| Variable | Purpose |
|---|---|
| `PLATFORM_API_URL` | HTTPS API base including `/api`, without a second `/api` suffix |
| `PLATFORM_API_KEY` | Active website bearer bot API key; currently has website superadmin authority |
| `DISCORD_BOT_TOKEN` | Discord gateway bot token |
| `DISCORD_OUTAGE_ALERT_USER_ID` | Local outage-alert DM recipient, as a decimal snowflake string |

For local development, the bot automatically reads `.env` from the current working directory. Exported environment variables override file values. Run `dotnet run --project src/SixMd.Bot` from the repository root; after rebuilding, `--no-build` also works. The file supports simple `KEY=value`, quoted values, comments and optional `export`; it does not execute shell expressions.

Gateway operation needs no application secret. The application identity is obtained from Discord after login. Guild, roles, channels, feature switches, welcome/nickname templates, timeouts, batch intervals, retries and retention come exclusively from `/discord/config` and authoritative website resources. The explicit welcome test posts a labeled message using the bot as the sample member and suppresses all mention pings. A queued test fails with `feature_disabled` if welcomes are disabled before execution. The default welcome omits unconfigured optional links and uses “the recruitment team” when no recruiter role is set. Custom templates retain their wording. Rendered messages must contain 1–2,000 characters. `.env` is ignored. Never put a real token into example files or shell command arguments.

For an interactive development run, load the secret environment through your process manager or shell environment, then run:

```sh
dotnet run --project src/SixMd.Bot --no-build
```

The application checks the website configuration and reconciliation indexes and probes all five event aggregates before enabling work. API/schema failures remain visible and trigger the local outage path. Nothing in the packet proves that migrations or endpoints are deployed. The website operator must deploy the branch, apply all listed Prisma migrations, generate the Prisma client, and run the website scheduler. **The bot does not run those migrations.**

## Discord installation

Use a dedicated test guild first. Install with the bot scope. Enable the privileged **Server Members** and **Message Content** intents in the Discord Developer Portal; obtain approval when Discord requires it. Gateway subscriptions include guild/member/ban, guild message/reaction, message content and direct-message events. No presence intent is requested.

Grant only the feature-required permissions: View Channels, Send Messages, Read Message History, Add Reactions, Embed Links, Attach Files, Manage Roles, Manage Nicknames, Moderate Members, Ban Members, and Manage Messages for evidence cleanup. Explicit everyone or non-mentionable-role pings additionally require the appropriate mention permission. Do not grant Administrator merely to get started. Place the bot's highest role above every role/member it needs to manage. Discord prevents timeouts of owners/administrators and limits timeout expiry to 28 days; website timeout policy enforces 24–672 hours.

The implementation checks guild/channel permissions, role manageability, managed/everyone roles, privilege-bearing self-service roles and member hierarchy on actions. It reports bounded issues and capabilities with the inventory observation time. Documentation review and compiled API usage are described in [Discord capabilities](docs/discord-capabilities.md); actual guild behavior remains an integration-test result.

## Rank and nickname synchronization

The website controls ranks. A missing Discord role mapping leaves the member’s existing roles in place and raises `rank_mapping_missing`. Nickname synchronization can still apply the website rank. With the default nickname format, an unranked member appears as their base name. A single name placeholder keeps space for the configured prefix and suffix when the displayed name needs shortening. If the decoration leaves no room for a complete character, the bot displays the base name alone.

Manual nickname edits use the website user ID and name revision observed when queued. A newer pending edit for the same guild member supersedes the older one. On a changed link, revision conflict or legacy queued edit without a user ID, the bot reloads the website name. Only the name revision is checked by the website write endpoint. A relink between the final lookup and the write remains possible. Removing a known rank decoration from a shortened display restores the formatted name and preserves the full website name.

## ORBAT participation

Announcements show start and end times in each Discord viewer’s timezone when timestamps are available. Choose **Sign up / Change slot** to open a private squad list. Each count shows how many roles you can choose, excluding your current slot. The role list shows occupancy, your current slot and the first reason for each disabled choice. Selecting an available role immediately signs you up or moves your existing signup. **Cancel signup** asks for confirmation. The bot checks the current signup again before submitting a move or cancellation.

**Availability** opens a private status picker. Saving replaces the whole note, including the reason and any estimates. Late arrival or early departure requires at least one estimate in whole minutes.

## State and execution

When switching a localhost development checkout to a **first** production deployment, keep the development journal intact. Use `--production-state` on every production start to keep production work in `state/production/`. If production already runs elsewhere, stop that instance and transfer its protected journal before starting here. Never start a second worker or use an empty journal to bypass uncertain work.

```sh
dotnet run --project src/SixMd.Bot -c Release -- --production-state --check-state
dotnet run --project src/SixMd.Bot -c Release -- --production-state
```

The first command checks local journal selection and readability without connecting or writing. A first deployment reports `no_existing_journal`. This is separate from the network and permission check (`--check`). Existing production installations using the default journal should continue using it.

Use exactly one process per website integration. The process takes an exclusive lock in `state/` under its working directory. The journal is permission-restricted, atomically replaced and flushed to disk. A corrupt/unsupported journal stops startup; it is never silently replaced. Preserve this directory during updates and restarts.

The journal stores verified configuration/time, five decimal-string resume cursors, an event inbox, command claim identity/generation, immutable report/interaction receipts, message-effect markers and IDs, name revisions/echoes, ban/release fences and pending evidence. It stores recovery information, not an independently editable policy. Configuration verification and the complete snapshot apply together. Heartbeats acknowledge the applied revision even when the website has saved a newer one.

JSON polling is the production feed. `EventStream` provides an optional tested SSE adapter with matching cursor/Last-Event-ID and the same atomic inbox/cursor commit. Aggregate events invalidate state; the executor fetches current website records. Reconciliation never publishes an unannounced ORBAT. Explicit announcement actions use saved destinations; automatic image/message edits use current render snapshots, empty allowed mentions and revision receipts. Stale receipts refetch and repair. Missing messages require the website's explicit no-ping repost action.

Bulk role execution journals page outcomes before submission. After a restart the bot retries pending reports using the original claim. Recovery never requests additional targets or changes roles. Access revocation stops new work, and a superseded claim leaves the report in the local journal for review.

Commands validate the live lease before effects; leases renew both during running work and durable retry waits. Terminal receipts replay without repeating their effects. Message creation records a stable footer marker before sending. After a lost response, the bot searches the destination for a single matching footer on its own messages. Explicit announcement edits check the target message directly. A matching command marker confirms delivery. After a definite rejection, a retry can proceed if the target has not changed. Missing or conflicting evidence after an uncertain write stops the action for operator review. No exactly-once Discord delivery claim is made. Desired role/nickname state is inspected before retries; uncertain timeout recovery preserves the original planned expiry. Local release fences persist before timeout clearing. Automatic join-role work is cancelled when its policy revision changes instead of applying new defaults to an earlier join.

Permission/validation failures stop; transient retries follow website policy. Join roles have at most three attempts, preserve partial success and use the longer of the website delay and any requested service wait. Single-choice menus validate the selected role and all roles to remove before changing membership. Discord processes each role change separately, so a failed network request can still leave a partial change. Discord.Net retries rate limits only, honoring its server waits. Timeout writes use a dedicated REST transport that schedules 429 retries through the durable worker and calculates a fresh full duration at each definite dispatch; uncertain responses reconcile the saved expiry against fresh REST member state. Timeout and 502 replay are not delegated blindly to the library. A freshness deadline/cancelled lease cancels affected work. Website interactions fail clearly during outages and are not queued for surprise later submission.

## Evidence and notifications

Moderation classification is returned by the website from captured trigger/member roles and configuration revision. Exemption takes precedence. The window is anchored to the original trigger, including cleanup retries. The executor downloads actual attachment bytes, enforces ten attachments/8 MiB decoded/12,000,000-byte request limits, uploads evidence and only then permits deletion. It checks for changed content before deletion. Inaccessible/oversized/changed captures leave source content alone and produce partial outcomes. Temporary uploads are restricted and bounded to 64 MiB of pending serialized evidence. Acknowledged content/bytes are removed from the local journal; metadata receipts remain. Evidence expiry, indefinite retention, manual deletion, restoration, seven-day recovery and final purge belong to the website scheduler.

Personal notifications require **both** the website message-type preference and delivery-method preference. Default `dmEnabled=true` does not enable any message types. Resource-specific training subscriptions are checked when an attendee has a linked training request. ORBAT notifications use the explicitly saved announcement destination. Training and promotion channel mentions use the optional website-owned trainingNotificationChannelId and promotionNotificationChannelId; empty destinations disable those channel methods. Ambiguous DM delivery is not blindly repeated. Explicit staff-authorized announcements and operational outage alerts have separate semantics.

Training messages distinguish scheduled, updated, cancelled and reminder events. The bot compares event versions with the current session and uses Discord timestamps. Reminders require a scheduled session starting within 24 hours and a matching event start time. Each Discord account gets at most one reminder attempt with a successful or uncertain result per session start, even when the roster grows. A rescheduled start can receive a new reminder. Training links go to the associated request or the profile training tab.

Cancellation events preserve the original active recipient and request identities before the website clears attendee links. The bot uses that immutable snapshot and rechecks current cancellation/delivery preferences and request subscriptions. Legacy cancellation events without a snapshot are skipped. Promotion DMs require the event’s website user, Discord account and new rank to match the current link and rank.

A blocked DM is recorded as a failed delivery and does not stop the next method or recipient. Definite transient failures follow the worker retry policy and recheck preferences. Uncertain sends are recorded without resending. Delivery records contain identifiers and outcome metadata only.

## Startup checks and diagnostics

From the repository root, run:

```sh
dotnet run --project src/SixMd.Bot -- --check
```

After a build, add `--no-build` before the final `--`. Preflight loads the four bootstrap values, validates the website snapshot, reads rank mappings, probes the existing startup indexes and five event feeds, connects to the Discord gateway and checks configured guild channels, required permissions and rank-role hierarchy. It uses GET-only website requests and a temporary gateway connection. It does not open or update recovery state, claim commands, publish heartbeats, attach interaction/action handlers, send messages or modify members. Website access auditing and Discord connection activity may still be recorded by those services. Existing workers can continue running independently.

Exit code 0 means the checks passed; warnings remain visible. Exit code 1 means a check failed or timed out. Unknown arguments return 2. The overall check is bounded to 90 seconds, including a 60-second gateway-ready wait. An unavailable or invalid website configuration stops the check before Discord. This is configuration/access evidence, not proof that every live action works. It does not exhaustively scan thread archives or perform a sync preview.

Normal startup now prints safe JSON stages for bootstrap loading, recovery-state access, Discord authentication, gateway readiness and worker startup. Failures identify the stage and a bounded code, such as `bootstrap_missing_value` with the field name, `website_unreachable`, `discord_authentication_failed` or `discord_privileged_intents_denied`. Raw exceptions, credentials, server/channel names and response bodies are omitted. Use `--help` for CLI usage. Press Ctrl+C to stop either mode.

## Deployment and operation

Container files are in `Dockerfile` and `deploy/compose.yaml`. The build stage restores locked dependencies, builds and runs the fake tests; the final runtime runs as UID/GID 10001. There are no published ports. A named volume preserves `/app/state`; with a bind mount, provision the directory for UID 10001 and mode 0700. Keep the secret `.env` mode 0600 and outside version control.

```sh
docker compose -f deploy/compose.yaml build
docker compose -f deploy/compose.yaml up -d
```

These commands start the gateway bot using your supplied credentials; run them only after the test-guild procedure and website checks. To use systemd, publish with `dotnet publish src/SixMd.Bot -c Release -o /tmp/6md-publish`, install the files under `/opt/6md-discord`, provision a `sixmd-discord` service account, place the four-value secret file at `/etc/6md-discord/bootstrap.env`, and install `deploy/6md-discord-bot.service`. The unit's working directory/state lives under `/var/lib/6md-discord`, with a restrictive umask. Adjust the documented dotnet executable path if the host runtime is elsewhere; this is deployment plumbing, not feature policy.

Use website heartbeat/diagnostics and immutable operation reports for health. Standard error emits only bounded codes, UTC time and website request correlation IDs; Discord.Net's raw logs are suppressed. No credential, response body, nickname, moderation content or attachment bytes belong in general logs. Monitor volume capacity; do not casually delete the journal to clear a backlog. Stop the process, securely back up state with the same temporary-evidence lifecycle (no indefinite duplicate of pending evidence), and inspect the website command/case and actual Discord state before resolving any uncertain record. Do not manually fabricate a successful receipt.

The outage recipient gets an initial notice, a separate stale-policy pause notice, and recovery notice, deduplicated in durable state. Delivery failures use bounded backoff; a failed/ambiguous DM is not reported as delivered. Recovery refreshes policy and authoritative state before ordinary work resumes.

Mod presets and full ORBAT cancellation are deferred. Live gateway coverage, thread integration checks, moderator actor attribution, and concurrent website release/authorization races require the concrete integration checks and contract corrections linked above.

Server-owner synchronization applies eligible rank roles below the bot’s highest role and reports nickname sync as `skipped` for the server owner. It preserves the owner’s existing nickname. Owner nickname edits, bans and timeouts remain blocked.

Thread-aware destinations and moderation discovery are implemented; see [thread support](docs/threads.md) for permissions, archive behavior, discovery limits and live acceptance steps.

### Message appearance

Set a square logo and wide banner under **Discord Admin → Message appearance** using direct public HTTPS image URLs. Both are optional. Only welcome messages use the wide banner. The logo appears on welcomes, menus, notifications, DMs, staff logs, alerts and private interaction responses. Live pings appear above the card. Mission announcements retain their roster, schedule and participation controls. Discord modal input forms keep their native layout.
