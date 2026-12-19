# Test-server smoke check — 2026-10-07

The user confirmed that the bot only has access to their test Discord server. A bounded 45-second run of the normal Release worker completed and stopped gracefully with exit code 0. Credentials were loaded from the owner-only `.env` and were not logged.

Read-only preflight confirmed website authentication, configured Discord guild access, enabled guild-member and message-content application intent flags, and HTTP 200 canonical envelopes from the announcement/menu indexes and all five event aggregates. Discord checks used an explicit API user-agent; initial generic urllib requests received HTTP 403.

The running worker cached configuration revision 1, persisted `deploymentVerified=true`, advanced ORBAT and Discord event cursors to 41 and 42, and completed 21 work items: 19 ORBAT invalidations, one Discord invalidation, and one gateway rank event. No work error codes or console errors were recorded. Gateway rank event receipt and verified inventory establish that the worker connected to the configured guild. There were no queued staff commands in the observed completed work.

The local Release build also passed with zero warnings/errors, 43/43 fake-adapter tests passed, and 176/176 recorded outbound requests passed the supplied OpenAPI validation.

This is startup, configuration and event-polling evidence. Welcome, announcements and honeypot moderation were disabled in the website configuration. Private signup/availability interactions, real role and nickname changes, message publication, timeout/ban operations, outage behavior and restart recovery still need deliberate scenarios from [test-guild.md](test-guild.md). No claim of full live feature acceptance is made. The bot was stopped after the test; recovery state remains under `state/`.
