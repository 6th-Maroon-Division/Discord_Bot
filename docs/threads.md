# Thread support

Implemented 2026-11-06; verified with fake discovery and message adapters. No live Discord changes were made during implementation.

Configured welcome, announcement, staff-log and reaction-menu destinations can be existing accessible thread IDs. Configuration verification resolves those IDs through REST, checks the parent channel's inherited permissions and uses Send Messages in Threads. Private-thread membership is checked when Manage Threads is absent. Messages, edits and seeded menu reactions use fresh channel state and refuse archived threads. Locked active threads require Manage Threads. The bot does not create threads, join private threads, unarchive threads or change their permissions.

Moderation cleanup discovers active threads and archived public/private threads under text, announcement and forum containers. Forum posts are threads; the forum container itself is not scanned as message history. Private archives use the full listing with Manage Threads, or the joined-private listing otherwise. Ordinary message channels remain covered. Cleanup retains the original trigger time minus 30 minutes, filters by the affected member, captures evidence before deleting, and deduplicates thread IDs. Reading/deleting archived messages does not intentionally unarchive a thread. Actual Discord permission failures remain partial failures.

Discovery is bounded to 1,000 returned entries per parent/list. Public and managed-private archives paginate in batches of 100 by archive timestamp. Discord.Net 3.20.1 exposes a timestamp argument for the joined-private archive endpoint, while Discord documents a snowflake cursor; the bot stops after a full first page of 100 instead of guessing a cursor. Without Manage Threads, private coverage is always marked limited because unjoined threads are invisible. Unreadable parents, failed discovery, stalled cursors and discovery limits count as cleanup failures; accessible targets still get processed. Cleanup retries remain bounded by existing policy. Discovery issues are included in subsequent heartbeat diagnostics while the process is running, with parent resource IDs and bounded codes. Incomplete cleanup is never reported as fully successful.

Required permissions on parent channels: View Channel, Read Message History, and Manage Messages for cleanup; Send Messages in Threads, Embed Links, Attach Files and Add Reactions for configured message/menu destinations. Manage Threads permits broader private-thread discovery and locked-thread operations. Creating public/private threads is not required by this implementation. A private thread otherwise requires an invitation. The application still needs its existing Guild Members and Message Content intents.

Live acceptance:

1. Use an active public thread as an announcement/menu destination; verify posting, editing, reactions and private button interactions.
2. Verify a forum post can be used as a destination and appears in moderation cleanup discovery.
3. Invite the bot into a private thread without Manage Threads; verify posting works, and diagnostics report incomplete private coverage.
4. With Manage Threads enabled, test private active and archived thread cleanup.
5. Put test-member messages inside and outside the original 30-minute window, and another member's message in the same thread. Verify only eligible messages are captured/deleted, and the website receives their real thread IDs.
6. Archive a thread containing eligible messages. Verify cleanup can read/delete permitted messages without reopening it. Explicit sends/edits/reaction seeding must refuse the archived destination.
7. Revoke history/deletion access or lock a thread during cleanup. Verify partial reporting, bounded retries and source preservation where capture/deletion is refused.
8. Exercise more than 100 archived threads to verify pagination, plus the 1,000-entry discovery bound. Without Manage Threads, a full joined-private page must report incomplete coverage.

Sources: [Discord threads](https://docs.discord.com/developers/topics/threads), [Discord.Net thread containers](https://docs.discordnet.dev/api/Discord.IThreadContainerChannel.html), [pinned SDK archive implementation](https://github.com/discord-net/Discord.Net/blob/3.20.1/src/Discord.Net.Rest/Entities/Channels/ThreadHelper.cs).
