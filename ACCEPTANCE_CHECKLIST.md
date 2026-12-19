# Bot acceptance results — 2026-10-04

This fills the handoff checklist without editing the supplied packet. **No live Discord or deployed website results are claimed.** PASS below means the named fake/contract check passed; PARTIAL means implementation exists with a stated integration limit; BLOCKED identifies missing external verification or a concrete website contract issue. Production acceptance remains open.

Validated locally: 43/43 fake-adapter tests and outbound OpenAPI request checks; pinned .NET 10.0.100 Release build with zero warnings/errors, executable fake-adapter suite, outbound request schema validation, Release publish and `--version`. Docker daemon access is denied on this host, so the container image was not built or run. Compose syntax resolves without loading secrets; systemd unit syntax verifies outside the sandbox (the sandbox attempt could not access user-lookup sockets). No service was installed or started.

## Build and configuration

| Handoff item | Status/evidence |
|---|---|
| Clean restore/build/test; pinned versions | PASS: locked restore; Release build; executable tests; SDK/global.json and package lock files. Container build BLOCKED by Docker daemon permission. |
| Only permitted local settings; configured public links | PASS: four-placeholder bootstrap; gateway derives application identity; website URLs used by coordinators. README/deployment files contain no feature-policy overrides. |
| Unsupported schema/permissions diagnostics; complete snapshot | PASS fake: `strict schema rejects incompatible version and out-of-range timeout`, `rejected snapshot does not acknowledge newer revision`; compiled permission inventory. Live permission revocation/hierarchy pending. |
| Saved/applied revision and inventory time | PASS fake: rejected revision heartbeat acknowledges old applied revision; observed inventory time included; outbound heartbeat validates against OpenAPI. |
| Cache expiry and outage/recovery alerts | PASS fake: `freshness expiry survives restart and same revision verification resets clock`, `outage and recovery alerts deduplicated across restart`. Actual DM delivery pending. |

## Recovery and claims

| Handoff item | Status/evidence |
|---|---|
| Five independent JSON/SSE resume cursors | PASS fake: final-page 64-bit cursor, duplicate invalidation, SSE agreement/string identity/restart tests; production uses JSON polling, optional SSE shares inbox commits. |
| Durable claim identity/generation; renewal while waiting | PASS fake: `website retry waits retain claim identity and renewal across long delays`, `lease refusal stops command before Discord side effect`. Running leases use a separate renewal scope; suspended work renewal runs in configuration loop. |
| Crash boundaries do not repeat messages/pings/bulk/punishment | PASS sampled fake boundaries: lost send response, uncertain absence, exact terminal acknowledgement replay, immutable preview replay, actual timeout reconciliation. PARTIAL: not every possible process-kill/network/Discord boundary has been exercised; real attachment/message and gateway recovery pending. |
| Revocation/cancellation/superseded generations stop | PASS fake refusal/fences; BLOCKED for continuing staff authorization during a successful general renewal: website correction requested. Bulk targets do revalidate authority. |
| Immutable report event IDs and contents | PASS fake replay-preserving report journal; outbound operation payloads validate. Website changed-payload 409 behavior is supplied reference evidence, not a live bot test. |

## Roles and members

| Handoff item | Status/evidence |
|---|---|
| Join/returning welcome even when roles fail | PASS fake: independent welcome/partial-join test; every live join queues separate welcome, role and rank/name work. Returning joins reuse a distinct joined-at identity. Real join/return/reconnect behavior pending. |
| Three attempts/partial success/explicit staff retry | PASS fake: three attempts with partial success preserved; staff claim uses the configured three-attempt policy and validates revision/fences. Full website-to-guild staff retry pending. |
| Honeypot ban cancels join work | PASS fake: `ban fence cancels join roles across restart`; background classification persists a ban fence and cancels in-flight member work. Live in-flight REST/rate-limit cancellation pending. |
| Reaction removal/single-choice/hierarchy/dangerous roles | PASS fake: staff-granted removal and category isolation/revoked-safety tests; adapter enforces role bits/hierarchy. Real reaction, custom emoji and hierarchy tests pending. |
| Deleted entries keep roles; reviewed removal scope | PASS fake: deleted-entry retention and reviewed-set/banned-member tests. No role-deletion API is used. |
| Rank/name/moderator/clear/unlink/delete convergence | PASS fake: truncation, optimistic conflict, stale observation and clearing tests. Website rank mappings drive roles; Discord role changes only reconcile. Unlinked/deleted identities stop synchronization and clear echo/name cache. Real moderator attribution remains unknown; manual-role and unlink/rejoin guild exercises pending. |
| Unlinked actionable linking reply | PARTIAL: private UI handles the website's actionable 404 with configured website URL; live linking flow pending. |

## Announcements and interactions

| Handoff item | Status/evidence |
|---|---|
| Explicit publication only; saved destination | PASS code path: creation only in explicit command coordinator; reconciliation iterates stored references and never publishes an unannounced ORBAT. Website per-ORBAT queue semantics inspected. Live publication pending. |
| Actual IDs acknowledged and reused | PASS fake: marker recovery and exact receipt replay; menu/announcement completions carry actual adapter IDs. Live Discord IDs/attachments pending. |
| Occupancy image refresh, no repeated mentions | PASS fake automatic render allowlist assertions. Live website-generated image occupancy/Discord attachment edit pending. |
| Stale repair; explicit missing-message repost | PASS fake: `automatic render stale receipt immediately repairs, never pings or reposts`, `missing announcement reports missing and does not recreate`. |
| Cutoffs/feature controls/eligibility | PASS fake schedule cutoff semantics; private UI fetches fresh member eligibility for choices and submission. Website adapters enforce capacity/prerequisites. Real deadline/contention/control UI pending. |
| Signup/change/cancel keys/ownership; availability semantics | PASS fake actual-author path/idempotency and mismatched duplicate checks. Availability uncertain-state reconciliation is implemented; BLOCKED for full server receipt guarantees because availability ignores idempotency headers/versioning. |
| Public output excludes reasons/evidence | PARTIAL: announcement builder selects public title/description/schedule and website-sanitized image; notes remain in ephemeral flows/evidence transport. Real unique-note/image/log privacy exercise pending. |
| Notification type AND method; default no types | PASS fake: defaults/type/method test. Training request subscriptions are checked. BLOCKED for training/promotion channel routing and full producer/recipient verification; no invented destinations or event names. |

## Moderation and evidence

| Handoff item | Status/evidence |
|---|---|
| Exempt/member/default/unclassified/no-role classification | PASS fake: captured-role/exempt/member/default/no-role/cosmetic matrix verifies website decision consumption and ban fencing; supplied service/tests define classification priorities. Full classification matrix has not been exercised against the deployed website/guild. |
| Timeout minimum from actual execution | PASS fake: uncertain timeout reconciliation keeps original expiry >=24 hours from persisted execution timestamp. Discord owner/admin/28-day behavior pending live checks. |
| Early release survives delayed retries/restart | PASS fake durable local fence and cleanup-after-release test; BLOCKED for a cross-service pending-release fence absent from the contract. |
| Fixed 30-minute window; accepted bytes before delete | PASS fake attachment and old-message/window tests; upload-order and response-loss tests. |
| Inaccessible/oversized failures preserve source | PASS fake failed upload/oversized captures; compiled inaccessible history handling. Complete thread/channel coverage pending. |
| Secure temporary lifecycle | PASS fake acknowledged content removal; 0700 directory/0600 journal; 64 MiB pending evidence cap. Website remains permanent retention owner. Pending bytes can upload independently after restart. Host volume protection/backups must be provisioned. |
| Cleanup after release without punishment change | PASS fake: cleanup-only PATCH omits status/timestamps; independently bounded cleanup journal. Website lifecycle/delete/restore/seven-day recovery remain website scheduler responsibilities and require live checks. |

## Reviewed bulk execution

| Handoff item | Status/evidence |
|---|---|
| Preview fixed, deduplicated/sequential and read-only | PASS fake immutable preview replay and no-role-mutation tests; <=100 pages/10,000 members. |
| Execution only after separate reviewed confirmation | PARTIAL: bot cannot confirm plans; only claims `bulk.execute`, then obtains server-reviewed targets. Live staff confirmation workflow pending. |
| Expiry/configuration/revocation rejects stale work | PARTIAL: current local revision checked; website `/targets` guards current plan/authority; fake lease refusal tested. Full website expiry/revocation integration pending. |
| Newly banned/completed excluded before page | PASS fake reviewed scope/ban skip test; server targets fetched before each member. Recorded page outcomes skip completed pages. |
| One outcome per member; partial failure not success | PASS outbound schema and coordinator failure semantics. Fake mixed/partial failure refuses success; real mixed pages pending. |
| Retry requires fresh preview | PASS code/API boundary: bot never creates/confirms/retries bulk plans. Website guard/retry tests inspected. Live workflow pending. |

## Handover

| Handoff item | Status/evidence |
|---|---|
| Operator intents/dependencies/state/health/recovery docs | PASS: README, capability review, correction requests, test-guild procedure, Docker/Compose/systemd files. |
| No real credentials/evidence in examples/fixtures/logs | PASS: placeholder-only examples and synthetic test content; raw API/library logs suppressed. Journal/evidence require restricted operator access. |
| Fake/contract results separate from real guild results | PASS: executable test output and contract validator say fake; this report explicitly records no live test. |
| Deferred mod presets/full ORBAT cancellation | PASS: neither exposed as a usable command/control; marked deferred in README. |

See [contract corrections](docs/contract-corrections.md) for the exact missing website guarantees and [test-guild procedure](docs/test-guild.md) for remaining externally authorized validation.
