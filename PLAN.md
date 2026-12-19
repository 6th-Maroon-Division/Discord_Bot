# Discord bot production-readiness continuation

Reconstructed on 2026-12-19 from this repository. This is a proposed continuation,
not a recovered copy of the laptop conversation or proof of production readiness.

## Goal

Make the bot ready for production with reliable recovery, correct authorization,
safe Discord effects, documented operational procedures and verified integration.

## Verified local baseline

`bash tools/verify.sh` passed on 2026-12-19:

- Locked dependency restore and Release build: zero warnings/errors.
- 77/77 tests passed using fake adapters.
- 375/375 recorded outbound requests matched the bundled OpenAPI snapshot.
- These checks made no live Discord calls and do not verify the deployed website.

The older counts in `docs/test-results.md` and `ACCEPTANCE_CHECKLIST.md` describe
earlier verification. `docs/live-smoke-2026-10-07.md` records a bounded startup
smoke test; `docs/threads.md` records later thread work. Neither establishes full
live acceptance. Existing acceptance documents need reconciliation with this baseline.

## Proposed work order

1. Compare `docs/contract-corrections.md` with the current website routes,
   validation, tests and OpenAPI. Its findings concern the bundled handoff snapshot
   and must be rechecked before treating them as current defects. Follow AGENTS.md
   cross-project coordination requirements when beginning shared API work.
2. Resolve and test confirmed authorization and concurrency gaps first:
   command authorization during lease renewal, pending timeout release versus
   delayed punishment, and availability receipt/version behavior.
3. Resolve confirmed feature-contract gaps: reviewed retries for exhausted
   autonomous moderation/cleanup, training/promotion channel destinations and
   cancellation recipients, and configuration/member schema differences.
4. Review bot recovery and operations against current code: restart and uncertain
   writes, rate limits and lease loss, evidence lifecycle, thread coverage,
   health reporting, protected persistent state and deployment artifacts.
   Add focused regression tests for confirmed defects.
5. Refresh acceptance and operator documentation, including obsolete claims that
   no live smoke test has occurred. Keep local, integration and live evidence distinct.
6. Validate container packaging and deployment configuration. Record unavailable
   checks as blockers rather than assuming success.
7. Carry out explicitly authorized test-guild scenarios in `docs/test-guild.md`
   and `docs/threads.md`. Record feature-level results before production sign-off.

## Working boundaries

- Keep credentials, player data, runtime journals and evidence out of Git.
- Do not infer server guarantees from the bot's bundled schema or fake tests.
- Live role changes, messages and moderation need an authorized test scope.
- Update this plan with verified findings and remaining steps so another session
  can continue without access to chat history.

## Current implementation status

The local website and bot now implement all six previously documented API gaps:
execution reservations and durable pending-release fencing; explicit staff-reviewed
moderation/cleanup retries; optional training/promotion channel destinations;
immutable cancellation recipients/request identities; nullable-name handling; and
shared structural settings generation plus semantic acceptance fixtures.

Configuration schema version 2 makes the coordinated upgrade explicit. The bot
blocks startup for unresolved pre-protocol punishment journals and never replays
unknown writes. See [protocol and rollout](docs/execution-protocol.md) for the
operational limits, credential ownership and upgrade procedure. Website changes
include a migration; none have been applied to a live database or deployed.

Next is reviewing the prepared changes and carrying out the coordinated rollout,
then authorized test-guild/container/deployment acceptance. Do not mark production
ready from fake-adapter or isolated database tests alone. The website report at
`orbat-web/docs/discord-production-readiness-2026-12-19.md` records verification.
