# Local validation — 2026-10-04

Latest local baseline (2026-12-19): `bash tools/verify.sh` passed with a clean
Release build, 91/91 fake-adapter tests and 448/448 outbound schema checks against the current version-2 contract.
The results below are historical. The later bounded live startup check is in
[live-smoke-2026-10-07.md](live-smoke-2026-10-07.md); feature acceptance remains
open. See [the continuation plan](../PLAN.md) for the current website review.

The bot is an integration candidate. These checks use fake adapters and HTTP handlers; they do not establish that the website contract is deployed or that Discord permissions work in a real guild.

| Check | Result |
| --- | --- |
| Locked NuGet restore, .NET SDK 10.0.100 | Passed |
| Release solution build (`-m:1`) | Passed; zero warnings and errors |
| Executable fake-adapter test suite | 43/43 passed |
| Recorded outbound website requests against supplied OpenAPI | 176/176 passed |
| Release publish and published executable `--version` | Passed |
| Compose validation without resolving bootstrap secrets | Passed |
| Host `systemd-analyze verify` | Passed; unrelated existing AnyDesk unit warning |
| Supplied manifest hashes | 95/95 unchanged |
| Docker image build/run | Blocked: host Docker socket permission denied |
| Live website and Discord guild checks | Pending: credentials and authorized test guild required |

The focused timeout tests verify that a definite HTTP 429 honors the longer server wait and recalculates the full duration on the next dispatch. An uncertain response preserves the dispatched expiry for reconciliation without automatic replay. The separate moderation test checks reconciliation without extending an existing timeout.

Run `tools/verify.sh` to repeat the build, fake tests and outbound contract checks. The contract validator uses the pinned jsonschema version's deprecated RefResolver API; its warning does not affect the passing checks. Follow [test-guild.md](test-guild.md) for live validation and [contract-corrections.md](contract-corrections.md) for required website changes. No service was installed or started, and no live Discord action was performed.
