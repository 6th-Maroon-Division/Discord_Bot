# Dev Discord visual previews

Run this from the bot repository root while the website is available at
`http://127.0.0.1:3000`. Test credentials are read from the existing secret file;
never put them in command arguments or committed fixtures.

```sh
dotnet restore tools/SixMd.Bot.VisualPreview --locked-mode
dotnet run --project tools/SixMd.Bot.VisualPreview -c Release -- --minutes 90
```

This is a separate executable. It never starts the normal bot runtime or its
role, nickname, moderation, evidence, cleanup or bulk workers. Its Discord adapter
rejects those mutations. It creates one labelled synthetic roster through the
localhost API and uses the website's real roster-image endpoint. Other domain
responses and mutations, including notification preferences, signup/availability
and training/promotion events, are emulated in memory. Preview configuration
changes do not overwrite the website configuration or real user preferences.

## Where examples go

| Messages | Destination |
| --- | --- |
| New-member, returning-member and test welcomes | Configured welcome channel |
| Mission publish, refresh, re-ping, repost, unavailable controls and personal mission channel notification | Configured announcement channel |
| Training scheduled/updated/reminder/cancelled | Configured training channel; dev fallback `discord-training-test` |
| Promotion | Configured promotion channel; dev fallback `promotion-announcement` |
| Moderation-case log example | Configured staff log |
| Reaction role menu | Configured menu channel; otherwise `admin-test` |
| Private signup/cancellation/availability screens and error examples | Interactive gallery in `admin-test` |
| Personal mission/training/promotion notifications and outage/expiry/recovery alerts | Only the configured test-alert recipient's DMs |

All samples are labelled visual tests. Mention rendering is preserved while
mention notifications are suppressed. Role-menu reactions have no assignment
handler. Private interactions are restricted to the test recipient. All preview
custom IDs use a run-specific namespace which ordinary bot handlers ignore.
Links to emulated training resources are illustrative; the real local roster link
and image are functional. Private reasons are not copied to the run manifest.

Use the gallery to inspect squad/role pagination, occupancy/restriction/temporary
states, moving a synthetic signup, keeping/confirming cancellation, empty and
existing availability, all three modal layouts, invalid timing inputs and API/
offline error text. These are visual exercises, not real account mutations or a
production acceptance sign-off.

The run writes an index, message-delivery manifest and local fixture ID under
`state/visual-preview/RUN_ID/` (ignored by Git). The gallery link is printed as
`preview_ready`. The bot stays connected for the selected duration; Stop visual
test disconnects it but leaves the examples in place for inspection.

## Reconnect without duplicating examples

```sh
dotnet run --project tools/SixMd.Bot.VisualPreview -c Release -- --minutes 90 --resume RUN_ID
```

Resume reuses the same roster, messages and gallery link, refreshes the scoped
controls, and sends no duplicate examples or DMs. Close and reopen private screens
after reconnecting; old ephemeral controls are not migrated. The resume process
verifies each message belongs to the bot and this run before editing it. Roster
images are reuploaded when their controls are refreshed.

The preview does not hold a global semaphore before acknowledging clicks. Each
actual interaction flow defers promptly before synthetic state I/O. If a click
times out while the process is stopped/reconnecting, reopen it from the gallery
after `preview_ready` appears.

## Recorded localhost/dev run — 2026-12-19

- Read-only localhost website and dev-guild preflight passed.
- 17 distinct channel examples plus the interactive gallery and 10 personal/
  operational DMs were sent; the manifest records 29 deliveries including edits.
- Publish/refresh/re-ping/repost and unavailable-control cards used the actual
  localhost PNG image. Channel destinations were existing dev channels.
- The first fixture submission was rejected for timestamp precision before any
  message was posted. The corrected fixture uses API-compatible millisecond
  timestamps.
- Controls were refreshed into a separate namespace and interaction queuing was
  removed after a cancellation timeout was reported during reconnect. The test
  recipient reopened the refreshed gallery and confirmed both Keep signup and
  Confirm cancellation respond. All five delivered roster embed URLs were fetched
  and verified as PNG images.
- Release build and the bot's 91 fake-adapter regression tests passed, including
  scoped button/select preservation and bounded loopback HTTP image access.
- 448 recorded fake outbound requests matched the current website contract.

Inspect an embedded roster through its image URL rather than assuming it must
appear in the API's attachment array; an [upstream report](https://github.com/discord/discord-api-docs/issues/4809)
documents omission of embed-consumed files from attachment metadata. Readback must
respect Discord rate-limit responses.

The recorded live session subsequently stopped cleanly after the recipient retest.
Messages and the local fixture remain for inspection; use resume to reactivate
private controls when another interactive review is wanted.
