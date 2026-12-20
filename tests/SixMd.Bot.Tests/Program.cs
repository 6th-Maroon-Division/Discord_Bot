using SixMd.Bot;
using SixMd.Bot.Tests;
using System.Net;
using System.Text;
using System.Text.Json;

var tests = new List<(string Name, Func<Task> Run)>();
void Test(string name, Func<Task> action) => tests.Add((name, action));
void Check(bool condition, string message = "assertion failed") { if (!condition) throw new Exception(message); }
async Task<T> Throws<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T e) { return e; } throw new Exception("Expected " + typeof(T).Name); }

Test("strict schema rejects incompatible version and out-of-range timeout", async () => {
    using var f = new Fixture();
    await Throws<ActionFailure>(() => { ConfigurationManager.Validate(f.Snapshot with { SchemaVersion = 1 }); return Task.CompletedTask; });
    await Throws<ActionFailure>(() => { ConfigurationManager.Validate(f.Snapshot with { Settings = f.Snapshot.Settings with { TimeoutHours = 23 } }); return Task.CompletedTask; });
    await f.Ready(); Check(f.Config.Current!.Revision == 7);
});
Test("freshness expiry survives restart and same revision verification resets clock", async () => {
    using var f = new Fixture(); await f.Ready(); f.Clock.Advance(901); await f.Restart(); Check(!f.Config.Fresh);
    await Throws<ActionFailure>(() => { f.Config.RequireFresh(); return Task.CompletedTask; });
    await f.Config.Verify(default); Check(f.Config.Fresh);
});
Test("rejected snapshot does not acknowledge newer revision", async () => {
    using var f = new Fixture(); await f.Ready(); f.Snapshot = f.Snapshot with { Revision = 8, SchemaVersion = 99 };
    await Throws<ActionFailure>(() => f.Config.Verify(default)); Check(f.Config.Current!.Revision == 7);
    await f.Config.Heartbeat(default); Check(f.Website.Requests.Last().Body.Number("appliedRevision") == 7);
});
Test("heartbeat keeps unnamed guild channels and bounds labels without splitting emoji", async () => {
    using var f = new Fixture(); await f.Ready();
    var prefix = new string('a', 99);
    f.Discord.Inventory = f.Discord.Inventory with {
        Channels = [new("100000000000000011", null!, false), new("100000000000000012", "announcements", true)],
        Roles = [new("100000000000000013", prefix + "🚀", true)]
    };
    await f.Config.Heartbeat(default);
    var metadata = f.Website.Requests.Last().Body.GetProperty("metadata");
    var channels = metadata.Items("channels");
    Check(channels.Length == 2 && channels[0].Text("name") == "Unnamed channel");
    Check(channels[0].Text("id") == "100000000000000011" && !channels[0].Flag("manageable"));
    Check(channels[1].Text("name") == "announcements" && channels[1].Flag("manageable"));
    Check(metadata.Items("roles").Single().Text("name") == prefix);
});
Test("final event page uses signed-64-bit decimal resume cursor atomically", async () => {
    using var f = new Fixture();
    const string cursor = "9223372036854775807";
    f.Website.Handler = (_, _, _, _) => new ApiPage<DomainEvent[]>([new(cursor, "member.name.changed", f.Clock.Now, Wire.Element(new { userId = 1 }))], new(null, cursor));
    await new EventPoller(f.Website, f.Store).Poll("member", default);
    await f.Restart(); var state = await f.Store.Read(); Check(state.Cursors["member"] == cursor && state.Work.ContainsKey("event:member:" + cursor));
    Check(!state.Cursors.ContainsKey("rank"));
});
Test("duplicate event does not duplicate durable invalidation", async () => {
    using var f = new Fixture();
    f.Website.Handler = (_, path, _, _) => path.Contains("cursor=0&") ? new ApiPage<DomainEvent[]>([new("9007199254740993", "rank.changed", f.Clock.Now, Wire.Element(new { }))], new(null, "9007199254740993")) : new ApiPage<DomainEvent[]>([], new(null, "9007199254740993"));
    var poller = new EventPoller(f.Website, f.Store); await poller.Poll("rank", default); await poller.Poll("rank", default);
    Check((await f.Store.Read()).Work.Count == 1);
});
Test("lost send response reconciles marker after restart without second send", async () => {
    using var f = new Fixture(); var outgoing = new OutgoingMessage("welcome", "stable-marker", [], []); f.Discord.FailSendAfterEffect = true;
    var confirmed = await f.Effects.SendOnce("effect", Fixture.Channel, outgoing, default);
    Check(f.Discord.Messages.ContainsKey(confirmed)); await f.Restart();
    var id = await f.Effects.SendOnce("effect", Fixture.Channel, outgoing, default); Check(f.Discord.Messages.ContainsKey(id)); Check(f.Discord.Calls.Count(x => x.StartsWith("send:")) == 1);
});
Test("a rejected welcome can retry but an uncertain one only recovers its own receipt", async () => {
    using var f = new Fixture(); var outgoing = new OutgoingMessage("welcome", "welcome:123", [], []);
    f.Discord.RejectNextWrite = true;
    var rejection = await Throws<ActionFailure>(() => f.Effects.SendOnce("welcome", Fixture.Channel, outgoing, default));
    Check(rejection.Retryable && !rejection.Uncertain);
    var sent = await f.Effects.SendOnce("welcome", Fixture.Channel, outgoing, default);
    var record = (await f.Store.Read()).Work["welcome"];
    await f.Store.Put(record with { Phase = "executing", Result = null });
    await f.Restart();
    Check(await f.Effects.SendOnce("welcome", Fixture.Channel, outgoing, default) == sent);
    Check(f.Discord.Calls.Count(c => c.StartsWith("send:")) == 1);
});
Test("explicit announcement retries recover edits, preserve newer changes and retry definite rejections", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { AnnouncementsEnabled = true, AnnouncementChannelId = Fixture.Channel, AllowEveryoneMention = true } };
    await f.Ready();
    const string id = "100000000000000099";
    f.Discord.Messages[id] = new(id, Fixture.Channel, Fixture.Member, "initial", f.Clock.Now, [], "command:1");
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/announcements/") ? new { announcement = new { messageId = id } } : new { name = "Operation" };
    using var http = new HttpClient(new StaticHttp());
    var announcements = new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, new(http), f.Locks);
    DiscordClaimedCommand Claim(int n) => new() { Id = n, Kind = "announcement.reping", ClaimToken = "claim", Generation = 1,
        Payload = Wire.Element(new { orbatId = 2, channelId = Fixture.Channel, mention = "everyone", missionText = "Mission" }) };
    f.Discord.FailEditAfterEffect = true;
    await announcements.Command(Claim(2), default);
    await announcements.Command(Claim(2), default);
    Check(f.Discord.Calls.Count(c => c.StartsWith("edit:")) == 1);
    f.Discord.RejectNextWrite = true;
    await Throws<ActionFailure>(() => announcements.Command(Claim(3), default));
    await announcements.Command(Claim(3), default);
    Check(f.Discord.Messages[id].Marker == "command:3");
    f.Discord.RejectNextWrite = true;
    await Throws<ActionFailure>(() => announcements.Command(Claim(4), default));
    f.Discord.Messages[id] = f.Discord.Messages[id] with { EditedAt = f.Clock.Now.AddSeconds(5), Content = "Newer edit" };
    var changed = await Throws<ActionFailure>(() => announcements.Command(Claim(4), default));
    Check(changed.Code == "message_changed");
    await f.Store.Put(new("announcement-effect:5", "announcement.effect", Claim(5).Payload, "executing"));
    var unknown = await Throws<ActionFailure>(() => announcements.Command(Claim(5), default));
    Check(unknown.Uncertain && f.Discord.Messages[id].Content == "Newer edit" && f.Discord.Calls.Count(c => c.StartsWith("edit:")) == 2);
});
Test("ambiguous matches and changed destinations never trigger another welcome", async () => {
    using var f = new Fixture();
    var outgoing = new OutgoingMessage("welcome", "welcome:123", [], []);
    await f.Store.Put(new("effect", "message.effect", Wire.Element(new { channel = Fixture.Channel, startedAt = f.Clock.Now }), "uncertain"));
    foreach (var id in new[] { "100000000000000091", "100000000000000092" })
        f.Discord.Messages[id] = new(id, Fixture.Channel, Fixture.Member, "welcome", f.Clock.Now, [], outgoing.Marker);
    var duplicate = await Throws<ActionFailure>(() => f.Effects.SendOnce("effect", Fixture.Channel, outgoing, default));
    var moved = await Throws<ActionFailure>(() => f.Effects.SendOnce("effect", "100000000000000093", outgoing, default));
    Check(duplicate.Code == "uncertain_message" && moved.Code == "message_target_changed" && f.Discord.Calls.Count == 0);
});
Test("uncertain absent message stops instead of duplicating welcome or ping", async () => {
    using var f = new Fixture(); await f.Store.Put(new("effect", "message.effect", Wire.Element(new { startedAt = f.Clock.Now }), "executing"));
    var failure = await Throws<ActionFailure>(() => f.Effects.SendOnce("effect", Fixture.Channel, new("text", "marker", [], []), default)); Check(failure.Uncertain && f.Discord.Calls.Count == 0);
});
Test("join partial grants preserved, three attempts terminate, welcome independent", async () => {
    using var f = new Fixture(); await f.Ready(); f.Discord.FailRoles.Add(Fixture.Role2); await f.Roles.Join(Fixture.Member, "join-1", default);
    var state = await f.Store.Read(); await f.Roles.Welcome(state.Work["welcome:join-1"], default);
    for (var n = 0; n < 3; n++) { state = await f.Store.Read(); await f.Roles.AssignJoin(state.Work["join:join-1"], default); f.Clock.Advance(n == 0 ? 10 : 30); }
    state = await f.Store.Read(); Check(state.Work["join:join-1"].Phase == "failed");
    Check(f.Discord.Calls.Count(x => x == $"role:{Fixture.Member}:{Fixture.Role1}:True") == 1);
    Check(f.Discord.Calls.Count(x => x == $"role:{Fixture.Member}:{Fixture.Role2}:True") == 3);
    Check(f.Discord.Calls.Count(x => x.StartsWith("send:")) == 1);
});
Test("ban fence cancels join roles across restart", async () => {
    using var f = new Fixture(); await f.Ready(); await f.Roles.Join(Fixture.Member, "join-ban", default);
    await f.Store.Change(s => s.BannedMembers.Add(Fixture.Member)); await f.Restart();
    await f.Roles.AssignJoin((await f.Store.Read()).Work["join:join-ban"], default); Check(!f.Discord.Calls.Any(x => x.StartsWith("role:")));
});
Test("reaction removal revokes staff-granted mapped role; deleted entry retains it", async () => {
    using var f = new Fixture(); var menu = Wire.Element(new RoleMenu("games", "Games", "", Fixture.Channel, false, [new("🎲", "Game", Fixture.Role1)]));
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], Menus = [menu] } }; await f.Ready();
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/menu-messages") ? new[] { new { menuId = "games", channelId = Fixture.Channel, messageId = "100000000000000099" } } : Array.Empty<object>();
    await f.Roles.Reaction(Fixture.Member, Fixture.Channel, "100000000000000099", "🎲", false, "reaction-1", default); Check(!f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role1));
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { Menus = [] } }; f.Website.Handler = (_, path, _, _) => path == "discord/config" ? f.Snapshot : path.StartsWith("discord/menu-messages") ? new[] { new { menuId = "games", channelId = Fixture.Channel, messageId = "100000000000000099" } } : Array.Empty<object>();
    await f.Config.Verify(default); f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1] };
    await f.Roles.Reaction(Fixture.Member, Fixture.Channel, "100000000000000099", "🎲", false, "reaction-2", default); Check(f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role1));
});
Test("general backoff never shortens service wait and jitter is nonnegative", async () => {
    using var f = new Fixture(); Check(RetryPolicy.Delay(f.Snapshot.Settings, 0, TimeSpan.FromHours(1), 0.5) == TimeSpan.FromHours(1));
    Check(RetryPolicy.Delay(f.Snapshot.Settings, 0, null, -1) == TimeSpan.FromSeconds(5)); await Task.CompletedTask;
});
Test("notification defaults require enabled type AND delivery method", async () => {
    var defaults = Wire.Element(new { dmEnabled = true, orbatAnnouncements = false, trainingReminders = false, channelMentionsEnabled = false });
    Check(!Notifications.Enabled(defaults, "orbatAnnouncements", "dmEnabled"));
    Check(Notifications.Enabled(Wire.Element(new { dmEnabled = true, orbatAnnouncements = true }), "orbatAnnouncements", "dmEnabled"));
    Check(!Notifications.Enabled(Wire.Element(new { dmEnabled = false, orbatAnnouncements = true }), "orbatAnnouncements", "dmEnabled")); await Task.CompletedTask;
});
Test("nickname truncation leaves website base intact and clearing restores accepted format", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { NicknameSync = true } }; await f.Ready();
    var linked = new DiscordMember { Id = 1, UserId = 2, DiscordId = Fixture.Member, Username = new string('A', 50), NameRevision = 2, UserRank = Wire.Element(new { currentRank = new { id = 1, name = "Private", abbreviation = "Pvt" }, retired = false }) };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { linked } : new { };
    await f.Roles.Sync(Fixture.Member, "initial", default); Check(f.Discord.Users[Fixture.Member].Nickname!.Length == 32 && linked.Username.Length == 50);
    await f.Roles.NicknameChanged(Fixture.Member, null, "clear", default);
    Check(!f.Website.Requests.Any(r => r.Method == "PATCH" && r.Path.EndsWith("/name")));
});
Test("optimistic name conflict restores current accepted name; stale observation never writes", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { NicknameSync = true } }; await f.Ready();
    var linked = new DiscordMember { Id = 1, UserId = 2, DiscordId = Fixture.Member, Username = "Alex", NameRevision = 8, UserRank = null };
    f.Website.Handler = (m, path, _, _) => m == HttpMethod.Patch && path.EndsWith("/name") ? throw new ApiFailure(409, "conflict", "c") : path.StartsWith("discord/members") ? new[] { linked } : new { };
    await f.Roles.Sync(Fixture.Member, "first", default);
    await f.Roles.NicknameChanged(Fixture.Member, "Old edit", "stale", default, 7, linked.UserId); Check(!f.Website.Requests.Any(r => r.Method == "PATCH"));
    await f.Roles.NicknameChanged(Fixture.Member, "Falcon", "edit", default, 8, linked.UserId); Check(f.Website.Requests.Any(r => r.Method == "PATCH")); Check(f.Discord.Users[Fixture.Member].Nickname == "Alex");
});
Test("outage and recovery alerts deduplicated across restart", async () => {
    using var f = new Fixture(); var alerts = new OutageAlerts(f.Discord, f.Store, Fixture.Member, f.Clock);
    await alerts.Update(false, false, default); await alerts.Update(false, false, default); await f.Restart();
    alerts = new(f.Discord, f.Store, Fixture.Member, f.Clock); await alerts.Update(false, false, default); await alerts.Update(false, true, default); await alerts.Update(true, false, default); await alerts.Update(true, false, default);
    Check(f.Discord.Calls.Count(c => c.StartsWith("dm:")) == 3);
});
Test("member mutations bind actual author and stable interaction idempotency key", async () => {
    using var f = new Fixture(); await f.Ready(); f.Website.Handler = (_, _, _, _) => new { id = 5 };
    var members = new MemberInteractions(f.Website, f.Store, f.Config);
    await members.Mutate("100000000000000088", Fixture.Member, 2, "signup", HttpMethod.Post, new { slotId = 9 }, default);
    await members.Mutate("100000000000000088", Fixture.Member, 2, "signup", HttpMethod.Post, new { slotId = 9 }, default);
    Check(f.Website.Requests.Count(x => x.Path.Contains("/signup")) == 1);
    var request = f.Website.Requests.Last(); Check(request.Path == $"discord/members/{Fixture.Member}/orbats/2/signup" && request.Key == "discord-100000000000000088" && !request.Body.TryGetProperty("userId", out _));
    await Throws<ActionFailure>(() => members.Mutate("100000000000000088", Fixture.Member, 2, "signup", HttpMethod.Post, new { slotId = 10 }, default));
});
Test("failed evidence upload leaves message undeleted; accepted bytes precede deletion", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 1, MemberId = Fixture.Member, GuildId = Fixture.Guild, OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    var m = new MessageState("100000000000000090", Fixture.Channel, Fixture.Member, "protected", f.Clock.Now.AddMinutes(-5), []); f.Discord.Messages[m.Id] = m;
    f.Website.Handler = (_, path, _, _) => path == "discord/evidence" ? throw new ApiFailure(503, "unavailable", null) : new { };
    using var http = new HttpClient(new StaticHttp()); var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    await moderation.Cleanup(mc, default); Check(f.Discord.Messages.ContainsKey(m.Id) && !f.Discord.Calls.Any(c => c.StartsWith("delete:")));
    f.Website.Handler = (_, _, _, _) => new { };
    await moderation.Cleanup(mc, default); Check(!f.Discord.Messages.ContainsKey(m.Id));
    var evidence = f.Website.Requests.Last(x => x.Path == "discord/evidence"); Check(evidence.Body.Text("content") == "protected"); Check((await f.Store.Read()).Work["evidence:1:" + m.Id].Payload.Text("content") == "");
});
Test("attachment bytes captured, oversized capture preserved, fixed 30 minute window", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 1, MemberId = Fixture.Member, GuildId = Fixture.Guild, OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    var valid = new MessageState("100000000000000091", Fixture.Channel, Fixture.Member, "", f.Clock.Now.AddMinutes(-10), [new("test.txt", "text/plain", "https://cdn.discordapp.com/attachments/test", 3)]);
    var huge = valid with { Id = "100000000000000092", Attachments = [new("big", "x", "https://cdn.discordapp.com/big", 9 * 1024 * 1024)] };
    var old = valid with { Id = "100000000000000093", SentAt = f.Clock.Now.AddMinutes(-31) };
    f.Discord.Messages[valid.Id] = valid; f.Discord.Messages[huge.Id] = huge; f.Discord.Messages[old.Id] = old;
    using var http = new HttpClient(new StaticHttp()); var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    await moderation.Cleanup(mc, default); Check(!f.Discord.Messages.ContainsKey(valid.Id) && f.Discord.Messages.ContainsKey(huge.Id) && f.Discord.Messages.ContainsKey(old.Id));
    var bytes = f.Website.Requests.First(x => x.Path == "discord/evidence").Body.Items("attachments")[0].Text("dataBase64"); Check(Convert.FromBase64String(bytes).SequenceEqual(new byte[] { 1, 2, 3 }));
});
Test("early release durable fence prevents reapplication and cleanup update omits punishment", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 4, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, path, _, _) => path == "discord/cases/4" ? mc : path.EndsWith("/execution") ? new { token = "fake-execution", replay = false } : new { };
    await f.Store.Change(s => s.ReleasedCases.Add(4)); await f.Restart();
    using var http = new HttpClient(new StaticHttp()); var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    await moderation.Punish(new("case:4", "moderation", Wire.Element(new { caseId = 4 })), default);
    Check(!f.Discord.Calls.Any(x => x.StartsWith("timeout:"))); Check(!f.Website.Requests.Last().Body.TryGetProperty("status", out _));
});
Test("lease refusal stops command before Discord side effect", async () => {
    using var f = new Fixture(); await f.Ready(); f.Website.Handler = (_, path, _, _) => path.EndsWith("/lease") ? throw new ApiFailure(409, "conflict", null) : new { };
    var command = new DiscordClaimedCommand { Id = 2, Kind = "menu.publish", ClaimToken = "claim", Generation = 1, Payload = Wire.Element(new { menuId = "games" }) };
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var announcements = new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks);
    var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock);
    var commands = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, announcements, moderation, new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    await commands.Run(new("command:2", "command", Wire.Element(command)), default); Check(f.Discord.Calls.Count == 0); Check((await f.Store.Read()).Work["command:2"].Phase == "superseded");
});
Test("bulk preview immutable pages cause no role mutations and final page seals", async () => {
    using var f = new Fixture(); await f.Ready();
    var plan = new DiscordBulkRoleAction { Id = 1, ConfigRevision = 7, Action = "apply_defaults", GuildId = Fixture.Guild, RoleIds = [Fixture.Role1] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/bulk-roles?") ? new[] { plan } : new { };
    var command = new DiscordClaimedCommand { Id = 9, Kind = "bulk.preview", ClaimToken = "claim", Generation = 1, Payload = Wire.Element(new { bulkRequestKey = "reviewed-1" }) };
    await new BulkActions(f.Website, f.Discord, f.Store, f.Config).Run(command, default);
    Check(!f.Discord.Calls.Any(x => x.StartsWith("role:"))); Check(f.Website.Requests.Last().Body.Flag("final"));
    var first = f.Website.Requests.Last().Body.GetRawText(); f.Discord.Users["100000000000000004"] = new("100000000000000004", "new", null, [], null);
    await new BulkActions(f.Website, f.Discord, f.Store, f.Config).Run(command, default); Check(f.Website.Requests.Last().Body.GetRawText() == first);
});
Test("bearer transport appends /api once; canonical errors preserve request correlation", async () => {
    HttpRequestMessage? request = null;
    using var http = new HttpClient(new StaticHttp(r => { request = r; return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"error\":{\"code\":\"forbidden\",\"message\":\"SECRET\"}}"), Headers = { { "X-Request-Id", "request-1" } } }; }));
    var api = new WebsiteClient(http, new(new("https://website.invalid/api/"), "fake-key", "fake-discord", Fixture.Member));
    var failure = await Throws<ApiFailure>(() => api.Get<JsonElement>("discord/config", default));
    Check(request!.RequestUri!.AbsolutePath == "/api/discord/config"); Check(request.Headers.Authorization!.Scheme == "Bearer");
    Check(failure.CorrelationId == "request-1" && !failure.Message.Contains("SECRET"));
});
Test("transport cancellation propagates and service retry-after is retained", async () => {
    using var http = new HttpClient(new StaticHttp(_ => new(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":{\"code\":\"rate_limited\"}}"), Headers = { { "Retry-After", "1200" } } }));
    var api = new WebsiteClient(http, new(new("https://website.invalid/api/"), "fake-key", "fake-token", Fixture.Member));
    var failure = await Throws<ApiFailure>(() => api.Get<JsonElement>("discord/config", default)); Check(failure.Retryable && failure.RetryAfter == TimeSpan.FromSeconds(1200));
    using var stop = new CancellationTokenSource(); stop.Cancel(); await Throws<OperationCanceledException>(() => api.Get<JsonElement>("discord/config", stop.Token));
});

Test("SSE header/cursor agreement and durable string identity", async () => {
    using var f = new Fixture();
    const string eventId = "9007199254740993";
    HttpRequestMessage? captured = null;
    var data = Wire.Element(new { data = new DomainEvent(eventId, "member.updated", f.Clock.Now, Wire.Element(new { userId = 1 })), meta = new { } });
    using var http = new HttpClient(new StaticHttp(r => { captured = r; return new(HttpStatusCode.OK) { Content = new StringContent("id: " + eventId + "\nevent: member.updated\ndata: " + data.GetRawText() + "\n\n", Encoding.UTF8, "text/event-stream") }; }));
    var stream = new EventStream(http, new(new("https://website.invalid/api/"), "fake-key", "fake-token", Fixture.Member));
    await Throws<ArgumentException>(async () => { await foreach (var _ in stream.Read("member", "0", "1", default)) { } });
    await foreach (var ev in stream.Read("member", "0", "0", default)) await EventStream.Commit(f.Store, "member", ev, default);
    Check(captured!.Headers.GetValues("Last-Event-ID").Single() == "0"); await f.Restart(); Check((await f.Store.Read()).Cursors["member"] == eventId);
});
Test("delayed terminal acknowledgement replays exact receipt without lease or effects", async () => {
    using var f = new Fixture(); await f.Ready();
    var claim = new DiscordClaimedCommand { Id = 22, Kind = "menu.publish", Generation = 1, ClaimToken = "stable", Payload = Wire.Element(new { menuId = "games" }) };
    var receipt = Wire.Element(new { success = true, result = new { channelId = Fixture.Channel, messageId = "100000000000000099" } });
    var work = new JournalEntry("command:22", "command", Wire.Element(claim), "acknowledge", Result: receipt); await f.Store.Put(work);
    int calls = 0; f.Website.Handler = (_, path, _, _) => path.EndsWith("/complete") && calls++ == 0 ? throw new ApiFailure(0, "website_timeout", null) : new { };
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, new(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks), new(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    await Throws<ApiFailure>(() => executor.Run(work, default)); await f.Restart();
    executor = new(f.Website, f.Store, f.Config, f.Roles, new(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks), new(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    await executor.Run((await f.Store.Read()).Work[work.Id], default); Check(f.Discord.Calls.Count == 0); var bodies = f.Website.Requests.Where(r => r.Path.EndsWith("/complete")).Select(r => r.Body.GetRawText()).ToArray(); Check(bodies.Length == 2 && bodies[0] == bodies[1]);
    Check(!f.Website.Requests.Any(r => r.Path.EndsWith("/lease")));
});
Test("automatic render stale receipt immediately repairs, never pings or reposts", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { AnnouncementsEnabled = true, AnnouncementChannelId = Fixture.Channel } }; await f.Ready();
    const string id = "100000000000000099"; f.Discord.Messages[id] = new(id, Fixture.Channel, Fixture.Member, "initial", f.Clock.Now, []);
    int revision = 1, posts = 0;
    f.Website.Handler = (method, path, _, _) => {
        if (path.StartsWith("discord/announcements?")) return new[] { new DiscordAnnouncementReference { Id = 1, OrbatId = 2, ChannelId = Fixture.Channel, MessageId = id } };
        if (method == HttpMethod.Post) { posts++; if (posts == 1) { revision = 2; throw new ApiFailure(409, "conflict", null); } return new { }; }
        return new { channelId = Fixture.Channel, messageId = id, contentRevision = new string((char)('a' + revision), 64), needsUpdate = true, missingAt = (string?)null, imageUrl = "https://website.invalid/orbats/2/opengraph-image", content = new { missionText = "latest-" + revision, orbatUrl = "https://website.invalid/orbats/2", orbat = new { name = "Operation" }, controls = new { signup = true, availability = true } } };
    };
    using var http = new HttpClient(new StaticHttp()); var announcements = new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, new(http), f.Locks);
    await announcements.Reconcile(default); Check(posts == 2 && f.Discord.Messages[id].Content == "latest-2"); Check(f.Discord.Calls.Count(c => c.StartsWith("edit:")) == 2 && !f.Discord.Calls.Any(c => c.StartsWith("send:")));
    Check(f.Discord.Outgoing.All(m => !m.MentionEveryone && m.MentionRoles.Length == 0 && m.MentionUsers.Length == 0));
});
Test("missing announcement reports missing and does not recreate", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { AnnouncementsEnabled = true, AnnouncementChannelId = Fixture.Channel } }; await f.Ready();
    f.Website.Handler = (method, path, _, _) => path.StartsWith("discord/announcements?") ? new[] { new DiscordAnnouncementReference { Id = 1, OrbatId = 2, ChannelId = Fixture.Channel, MessageId = "100000000000000099" } } : method == HttpMethod.Get ? new { channelId = Fixture.Channel, messageId = "100000000000000099", contentRevision = new string('a', 64), needsUpdate = true, content = new { controls = new { } } } : new { };
    using var http = new HttpClient(new StaticHttp()); await new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, new(http), f.Locks).Reconcile(default);
    Check(f.Website.Requests.Last().Body.Text("outcome") == "missing" && !f.Discord.Calls.Any(c => c.StartsWith("send:")));
});
Test("bulk reviewed execution skips bans and never expands reviewed membership", async () => {
    using var f = new Fixture(); await f.Ready();
    var newMember = "100000000000000004"; f.Discord.Users[newMember] = new(newMember, "new", null, [], null);
    var plan = new DiscordBulkRoleAction { Id = 1, ConfigRevision = 7, Action = "apply_defaults", GuildId = Fixture.Guild, RoleIds = [Fixture.Role1] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/bulk-roles?") ? new[] { plan } : path.EndsWith("/targets") ? new { action = "apply_defaults", roleIds = new[] { Fixture.Role1 }, memberIds = Array.Empty<string>(), skippedBanMemberIds = new[] { Fixture.Member }, recordedOutcomes = (object?)null, nextPage = (int?)null } : path.StartsWith("ranks/") ? Array.Empty<object>() : new { };
    await new BulkActions(f.Website, f.Discord, f.Store, f.Config).Run(new() { Id = 10, Kind = "bulk.execute", ClaimToken = "claim", Generation = 1, Payload = Wire.Element(new { bulkRequestKey = "reviewed-1" }) }, default);
    Check(!f.Discord.Calls.Any(c => c.StartsWith("role:"))); var outcome = f.Website.Requests.Last().Body.Items("outcomes").Single(); Check(outcome.Text("memberId") == Fixture.Member && outcome.Text("status") == "skipped");
});
Test("single-choice replacement affects only the same category and enforces revoked role safety", async () => {
    using var f = new Fixture(); var unrelated = "100000000000000023";
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], Menus = [Wire.Element(new RoleMenu("games", "Games", "", Fixture.Channel, true, [new("1", "one", Fixture.Role1), new("2", "two", Fixture.Role2)]))] } }; await f.Ready();
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1, unrelated] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/menu-messages") ? new[] { new { menuId = "games", channelId = Fixture.Channel, messageId = "100000000000000099" } } : Array.Empty<object>();
    await f.Roles.Reaction(Fixture.Member, Fixture.Channel, "100000000000000099", "2", true, "one-choice", default);
    Check(f.Discord.Users[Fixture.Member].Roles.Contains(unrelated) && f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role2) && !f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role1));
    f.Discord.UnsafeRole = _ => true; await Throws<ActionFailure>(() => f.Roles.Reaction(Fixture.Member, Fixture.Channel, "100000000000000099", "2", false, "unsafe-role", default));
});
Test("observed timeout after uncertain response reconciles without extending expiry", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 5, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, path, _, _) => path == "discord/cases/5" ? mc : path.EndsWith("/execution") ? new { token = "fake-execution", replay = false } : new { };
    using var http = new HttpClient(new StaticHttp()); var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    var work = new JournalEntry("case:5", "moderation", Wire.Element(new { caseId = 5 })); f.Discord.FailTimeoutAfterEffect = true;
    await Throws<ActionFailure>(() => moderation.Punish(work, default)); var until = f.Discord.Users[Fixture.Member].TimeoutUntil;
    f.Clock.Advance(60); await f.Restart(); moderation = new(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    await moderation.Punish((await f.Store.Read()).Work[work.Id], default); Check(f.Discord.Calls.Count(c => c.StartsWith("timeout:")) == 1 && f.Discord.Users[Fixture.Member].TimeoutUntil == until);
    var receipt = f.Website.Requests.First(r => r.Method == "PATCH" && r.Body.Text("status") == "applied"); Check(DateTimeOffset.Parse(receipt.Body.Text("timeoutUntil")) - DateTimeOffset.Parse(receipt.Body.Text("appliedAt")) >= TimeSpan.FromHours(24));
});
Test("website retry waits retain claim identity and renewal across long delays", async () => {
    using var f = new Fixture(); await f.Ready(); var claim = new DiscordClaimedCommand { Id = 2, Kind = "sync.all", Generation = 3, ClaimToken = "identity", Payload = Wire.Element(new { }) };
    var work = new JournalEntry("command:2", "command", Wire.Element(claim), Due: f.Clock.Now.AddSeconds(900)); await f.Store.Put(work);
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, new(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks), new(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    await executor.MaintainLeases(default); var request = f.Website.Requests.Last(); Check(request.Path == "discord/commands/2/lease" && request.Body.Text("claimToken") == "identity" && request.Body.Number("generation") == 3);
});
Test("legacy overnight schedule matches website cutoff", async () => {
    var cutoff = Schedule.Cutoff(Wire.Element(new { eventDate = "2026-10-04T00:00:00Z", startTime = "23:00", endTime = "01:00" })); Check(cutoff == DateTimeOffset.Parse("2026-10-05T01:00:00Z")); await Task.CompletedTask;
});

Test("changed defaults cancel an older pending join without granting the new set", async () => {
    using var f = new Fixture(); await f.Ready(); f.Discord.FailRoles.Add(Fixture.Role2); await f.Roles.Join(Fixture.Member, "policy-change", default);
    await f.Roles.AssignJoin((await f.Store.Read()).Work["join:policy-change"], default);
    const string newRole = "100000000000000023";
    f.Snapshot = f.Snapshot with { Revision = 8, Settings = f.Snapshot.Settings with { DefaultRoleIds = [newRole] } }; await f.Config.Verify(default); f.Clock.Advance(10);
    await f.Roles.AssignJoin((await f.Store.Read()).Work["join:policy-change"], default);
    Check(!f.Discord.Calls.Any(c => c.Contains(newRole))); Check(f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role1));
    Check(f.Website.Requests.Any(r => r.Path == "discord/operations" && r.Body.Text("status") == "cancelled" && r.Body.Number("configRevision") == 7));
});
Test("rank addition precedes obsolete removal and unrelated roles remain", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], RankRoleSync = true } }; await f.Ready();
    var linked = new DiscordMember { Id = 1, UserId = 2, DiscordId = Fixture.Member, Username = "Alex", NameRevision = 1, UserRank = Wire.Element(new { currentRank = new { id = 2, name = "Corporal", abbreviation = "Cpl" }, retired = false }) };
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1, "100000000000000023"] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { linked } : path.StartsWith("ranks/discord-roles") ? new[] { new { rankId = 1, discordRoleId = Fixture.Role1 }, new { rankId = 2, discordRoleId = Fixture.Role2 } } : new { };
    await f.Roles.Sync(Fixture.Member, "promotion", default); var changes = f.Discord.Calls.Where(c => c.StartsWith("role:")).ToArray();
    Check(changes[0].EndsWith(Fixture.Role2 + ":True") && changes[1].EndsWith(Fixture.Role1 + ":False")); Check(f.Discord.Users[Fixture.Member].Roles.Contains("100000000000000023"));
});
Test("missing rank mapping does not strip existing rank roles", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], RankRoleSync = true } }; await f.Ready();
    var linked = new DiscordMember { Id = 1, UserId = 2, DiscordId = Fixture.Member, Username = "Alex", NameRevision = 1, UserRank = Wire.Element(new { currentRank = new { id = 2, name = "Corporal", abbreviation = "Cpl" }, retired = false }) };
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { linked } : path.StartsWith("ranks/discord-roles") ? new[] { new { rankId = 1, discordRoleId = Fixture.Role1 } } : new { };
    await Throws<ActionFailure>(() => f.Roles.Sync(Fixture.Member, "missing-map", default)); Check(f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role1) && !f.Discord.Calls.Any(c => c.StartsWith("role:")));
});
Test("changed content after evidence capture is never deleted", async () => {
    using var f = new Fixture(); await f.Ready(); var id = "100000000000000097";
    f.Discord.Messages[id] = new(id, Fixture.Channel, Fixture.Member, "original", f.Clock.Now, []);
    f.Website.Handler = (_, path, _, _) => { if (path == "discord/evidence") f.Discord.Messages[id] = f.Discord.Messages[id] with { Content = "new content" }; return new { }; };
    using var http = new HttpClient(new StaticHttp());
    await new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Cleanup(new() { Id = 1, MemberId = Fixture.Member, GuildId = Fixture.Guild, OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings }, default);
    Check(f.Discord.Messages[id].Content == "new content" && !f.Discord.Calls.Any(c => c.StartsWith("delete:"))); Check(f.Website.Requests.Last().Body.GetProperty("cleanup").Items("messages").Single().Text("errorCode") == "capture_changed");
});
Test("availability validates status and timing before submission", async () => {
    foreach (var invalid in new[] { "", " ", "-1", "3.5", "2147483648" })
        await Throws<ActionFailure>(() => Task.FromResult(AvailabilityNote.Parse("late_unsure", "", invalid, null)));
    await Throws<ActionFailure>(() => Task.FromResult(AvailabilityNote.Parse("absent", "", "5", null)));
    await Throws<ActionFailure>(() => Task.FromResult(AvailabilityNote.Parse("other", "", null, null)));
    Check(AvailabilityNote.Parse("late_unsure", "", "0", "7").LateMinutes == 0);
    var early = AvailabilityNote.Parse("late_unsure", " reason ", "", "10");
    Check(AvailabilityNote.Describe(Wire.Element(early)) == "Arriving late or leaving early\nLeaving 10 min early\nreason");
    Check(AvailabilityNote.Describe(JsonSerializer.Deserialize<JsonElement>("null")) == "No availability note.");
});
Test("availability accepts null estimates and replays without storing the reason", async () => {
    using var f = new Fixture(); await f.Ready();
    var members = new MemberInteractions(f.Website, f.Store, f.Config);
    var note = AvailabilityNote.Parse("absent", "private reason", null, null);
    f.Website.Handler = (_, _, _, _) => note;
    Task<JsonElement> Save() => members.Mutate("100000000000000089", Fixture.Member, 2, "availability", HttpMethod.Patch, note, default);
    await Save();
    var receipt = await Save();
    Check(receipt.Text("status") == "absent" && !receipt.TryGetProperty("reason", out _));
    Check(f.Website.Requests.Single(r => r.Method == "PATCH").Body.GetProperty("lateMinutes").ValueKind == JsonValueKind.Null);
    Check(!Wire.Element((await f.Store.Read(default)).Work).GetRawText().Contains("private reason"));
});
Test("uncertain availability reconciles success without repeating PATCH", async () => {
    using var f = new Fixture(); await f.Ready(); var body = AvailabilityNote.Parse("late_unsure", "private", "12", null); JsonElement note = Wire.Element(body);
    f.Website.Handler = (method, _, _, _) => method == HttpMethod.Patch ? throw new ApiFailure(0, "website_timeout", null) : note;
    var service = new MemberInteractions(f.Website, f.Store, f.Config);
    await Throws<ApiFailure>(() => service.Mutate("availability-1", Fixture.Member, 2, "availability", HttpMethod.Patch, body, default));
    await service.Mutate("availability-1", Fixture.Member, 2, "availability", HttpMethod.Patch, body, default); Check(f.Website.Requests.Count(r => r.Method == "PATCH") == 1);
});
Test("uncertain availability cannot overwrite a newer accepted note", async () => {
    using var f = new Fixture(); await f.Ready();
    f.Website.Handler = (method, _, _, _) => method == HttpMethod.Patch ? throw new ApiFailure(0, "website_timeout", null) : new { status = "absent", reason = "newer" };
    var service = new MemberInteractions(f.Website, f.Store, f.Config); var body = new { status = "unsure", reason = "private" };
    await Throws<ApiFailure>(() => service.Mutate("availability-2", Fixture.Member, 2, "availability", HttpMethod.Patch, body, default));
    var failure = await Throws<ActionFailure>(() => service.Mutate("availability-2", Fixture.Member, 2, "availability", HttpMethod.Patch, body, default)); Check(failure.Uncertain && f.Website.Requests.Count(r => r.Method == "PATCH") == 1);
});
Test("website moderation decisions use captured roles and exemptions without local reclassification", async () => {
    const string membership = "100000000000000023", exemption = "100000000000000024", cosmetic = "100000000000000025";
    foreach (var (roleIds, expected) in new[] { (new[] { exemption, membership }, "exempt"), (new[] { membership }, "timeout"), (new[] { Fixture.Role1 }, "ban"), (Array.Empty<string>(), "ban"), (new[] { cosmetic }, "ban") }) {
        using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { HoneypotEnabled = true, HoneypotChannelId = Fixture.Channel, StaffLogChannelId = Fixture.Channel, MembershipRoleIds = [membership], ExemptRoleIds = [exemption] } }; await f.Ready();
        f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = roleIds };
        f.Website.Handler = (_, path, _, _) => path == "discord/cases" ? new DiscordCase { Id = 1, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = expected, Status = expected == "exempt" ? "exempt" : "pending", ConfigSnapshot = f.Snapshot.Settings } : new { };
        using var http = new HttpClient(new StaticHttp());
        await new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Trigger(new("100000000000000099", Fixture.Channel, Fixture.Member, "trigger", f.Clock.Now, []), default);
        var request = f.Website.Requests.Last(); Check(request.Path == "discord/cases" && request.Body.Items("roleIds").Select(v => v.GetString()).SequenceEqual(roleIds)); Check((await f.Store.Read()).BannedMembers.Contains(Fixture.Member) == (expected == "ban")); Check(f.Discord.Calls.Count == 0);
    }
});
Test("lost bulk outcomes recover after restart without a new lease or more Discord writes", async () => {
    using var f = new Fixture(); await f.Ready();
    var plan = new DiscordBulkRoleAction { Id = 14, ConfigRevision = 7, Action = "apply_defaults", GuildId = Fixture.Guild, RoleIds = [Fixture.Role1] };
    var command = new DiscordClaimedCommand { Id = 10, Kind = "bulk.execute", ClaimToken = "claim", Generation = 1, Payload = Wire.Element(new { bulkRequestKey = "reviewed-1" }) };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/bulk-roles?") ? new[] { plan }
        : path.EndsWith("/targets") ? new { roleIds = plan.RoleIds, memberIds = new[] { Fixture.Member }, skippedBanMemberIds = Array.Empty<string>(), recordedOutcomes = (object?)null, nextPage = (int?)null }
        : path.StartsWith("ranks/") ? Array.Empty<object>() : throw new ApiFailure(503, "lost_response", null);
    await Throws<ApiFailure>(() => new BulkActions(f.Website, f.Discord, f.Store, f.Config).Run(command, default));
    var sent = f.Website.Requests.Last();
    Check(sent.Path == "discord/bulk-roles/14/outcomes" && sent.Body.Items("outcomes").Single().Text("status") == "applied");
    await f.Restart();
    f.Website.Handler = (_, path, _, _) => path == sent.Path ? new { } : throw new Exception("Recovery must only submit outcomes");
    var bulk = new BulkActions(f.Website, f.Discord, f.Store, f.Config);
    await bulk.RecoverReceipts(f.Clock.Now, default);
    await bulk.RecoverReceipts(f.Clock.Now, default);
    Check(f.Website.Requests.Count(r => r.Path == sent.Path) == 2 && sent.Body.GetRawText() == f.Website.Requests.Last().Body.GetRawText());
    Check(f.Discord.Calls.Count(c => c.StartsWith("role:")) == 1);
});
Test("receipt recovery backs off on outages and stops on a superseded claim", async () => {
    using var f = new Fixture(); await f.Ready();
    var entry = new JournalEntry("bulk-outcomes:17:0", "bulk.outcomes", Wire.Element(new {
        claimToken = "claim", generation = 1, page = 0, outcomes = new[] { new { memberId = Fixture.Member, status = "applied" } }
    }), Result: Wire.Element(new { planId = 17 }));
    await f.Store.Put(entry);
    var bulk = new BulkActions(f.Website, f.Discord, f.Store, f.Config);
    var attempts = 0;
    f.Website.Handler = (_, _, _, _) => throw new ApiFailure(++attempts == 1 ? 503 : 409, "receipt_error", null);
    await bulk.RecoverReceipts(f.Clock.Now, default);
    await bulk.RecoverReceipts(f.Clock.Now, default);
    Check(attempts == 1);
    var due = (await f.Store.Read()).Work[entry.Id].Due!.Value;
    await bulk.RecoverReceipts(due, default);
    await bulk.RecoverReceipts(due, default);
    Check(attempts == 2 && (await f.Store.Read()).Work[entry.Id].Phase == "failed" && f.Discord.Calls.Count == 0);
});
Test("revocation during a bulk page preserves partial results and stops role changes", async () => {
    using var f = new Fixture(); await f.Ready();
    var plan = new DiscordBulkRoleAction { Id = 15, ConfigRevision = 7, Action = "apply_defaults", GuildId = Fixture.Guild, RoleIds = [Fixture.Role1] };
    var command = new DiscordClaimedCommand { Id = 11, Kind = "bulk.execute", ClaimToken = "claim", Generation = 1, Payload = Wire.Element(new { bulkRequestKey = "reviewed-2" }) };
    int reads = 0;
    f.Website.Handler = (_, path, _, _) => {
        if (path.StartsWith("discord/bulk-roles?")) return new[] { plan };
        if (path.StartsWith("ranks/")) return Array.Empty<object>();
        if (path.EndsWith("/targets")) {
            if (++reads == 3) throw new ApiFailure(403, "forbidden", null);
            return new { roleIds = plan.RoleIds, memberIds = new[] { Fixture.Member, "100000000000000041", "100000000000000042" }, skippedBanMemberIds = Array.Empty<string>(), recordedOutcomes = (object?)null, nextPage = (int?)null };
        }
        return new { };
    };
    var bulk = new BulkActions(f.Website, f.Discord, f.Store, f.Config);
    await Throws<ApiFailure>(() => bulk.Run(command, default));
    Check(reads == 3 && f.Discord.Calls.Count(c => c.StartsWith("role:")) == 1);
    var sent = f.Website.Requests.Last();
    Check(sent.Path == "discord/bulk-roles/15/outcomes");
    Check(sent.Body.Items("outcomes").Select(item => item.Text("status")).SequenceEqual(new[] { "applied", "failed", "skipped" }));
});
Test("bulk partial failure records failed outcome and refuses successful completion", async () => {
    using var f = new Fixture(); await f.Ready(); f.Discord.FailRoles.Add(Fixture.Role1);
    var plan = new DiscordBulkRoleAction { Id = 1, ConfigRevision = 7, Action = "apply_defaults", GuildId = Fixture.Guild, RoleIds = [Fixture.Role1] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/bulk-roles?") ? new[] { plan } : path.EndsWith("/targets") ? new { roleIds = new[] { Fixture.Role1 }, memberIds = new[] { Fixture.Member }, skippedBanMemberIds = Array.Empty<string>(), recordedOutcomes = (object?)null, nextPage = (int?)null } : path.StartsWith("ranks/") ? Array.Empty<object>() : new { };
    var failure = await Throws<ActionFailure>(() => new BulkActions(f.Website, f.Discord, f.Store, f.Config).Run(new() { Id = 10, Kind = "bulk.execute", ClaimToken = "claim", Generation = 1, Payload = Wire.Element(new { bulkRequestKey = "reviewed-1" }) }, default));
    Check(failure.Code == "bulk_partial_failure" && f.Website.Requests.Last().Body.Items("outcomes").Single().Text("status") == "failed");
});

Test("gateway events from another guild never apply configured-guild roles or welcomes", async () => {
    using var f = new Fixture(); await f.Ready();
    f.Website.Handler = (_, path, _, _) => path == "discord/config" ? f.Snapshot : path.StartsWith("events?") ? new ApiPage<DomainEvent[]>([], new(null, "0")) : path == "discord/commands/claim" ? null : path.Contains("heartbeat") ? new { } : Array.Empty<object>();
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock);
    var announcements = new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, announcements, moderation, new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    var runtime = new BotRuntime(f.Website, f.Discord, f.Store, f.Config, f.Roles, moderation, announcements, executor, new(f.Website, f.Store), new(f.Discord, f.Store, Fixture.Member, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    await runtime.Queue("gateway.join", new { member = Fixture.Member, guild = "100000000000000009" }, "other-guild");
    using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
    try { await runtime.Run(stop.Token); } catch (OperationCanceledException) { }
    Check(!f.Discord.Calls.Any(c => c.StartsWith("role:") || c.StartsWith("send:"))); Check((await f.Store.Read()).Work["other-guild"].Phase == "done");
});

Test("timeout 429 preserves server wait and recalculates full duration at next dispatch", async () => {
    using var f = new Fixture(); var attempts = 0; TimeoutDispatch? planned = null;
    using var http = new HttpClient(new StaticHttp(request => {
        Check(planned is not null, "plan must persist before HTTP dispatch");
        Check(request.Headers.Authorization?.Scheme == "Bot" && request.Headers.Authorization.Parameter == "fake-token");
        Check(request.RequestUri!.AbsolutePath == $"/api/v10/guilds/{Fixture.Guild}/members/{Fixture.Member}");
        var body = JsonSerializer.Deserialize<JsonElement>(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        Check(body.GetProperty("communication_disabled_until").GetDateTimeOffset() == planned!.TimeoutUntil);
        return ++attempts == 1 ? new(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"retry_after\":1200}"), Headers = { { "Retry-After", "900" } } } : new(HttpStatusCode.NoContent);
    }));
    var transport = new DiscordTimeoutTransport(http, "fake-token", f.Clock);
    Task Save(TimeoutDispatch dispatch) { planned = dispatch; return Task.CompletedTask; }
    var first = f.Clock.GetUtcNow();
    var failure = await Throws<ActionFailure>(() => transport.Apply(Fixture.Guild, Fixture.Member, TimeSpan.FromHours(24), Save, default));
    Check(failure.Retryable && !failure.Uncertain && failure.Wait == TimeSpan.FromSeconds(1200) && attempts == 1);
    f.Clock.Advance(1200);
    var result = await transport.Apply(Fixture.Guild, Fixture.Member, TimeSpan.FromHours(24), Save, default);
    Check(result.AppliedAt == first.AddSeconds(1200) && result.TimeoutUntil == result.AppliedAt.AddHours(24) && attempts == 2);
});
Test("lost timeout response retains dispatched expiry for reconciliation without automatic replay", async () => {
    using var f = new Fixture(); var attempts = 0; TimeoutDispatch? planned = null;
    using var http = new HttpClient(new StaticHttp(_ => { attempts++; throw new HttpRequestException("lost response"); }));
    var transport = new DiscordTimeoutTransport(http, "fake-token", f.Clock);
    var failure = await Throws<ActionFailure>(() => transport.Apply(Fixture.Guild, Fixture.Member, TimeSpan.FromHours(24), dispatch => { planned = dispatch; return Task.CompletedTask; }, default));
    Check(failure.Uncertain && attempts == 1 && planned!.TimeoutUntil == f.Clock.GetUtcNow().AddHours(24));
});

Test("bootstrap loads local dotenv safely with exported environment precedence", async () => {
    var path = Path.Combine(Path.GetTempPath(), "sixmd-env-" + Guid.NewGuid().ToString("N"));
    try {
        await File.WriteAllTextAsync(path, "# local bootstrap\nPLATFORM_API_URL=http://localhost:3000/api\nexport PLATFORM_API_KEY='local-key'\nDISCORD_BOT_TOKEN=\"local-token\"\nDISCORD_OUTAGE_ALERT_USER_ID=100000000000000001 # recipient\nOTHER_KEY=ignored\n");
        var local = Bootstrap.Load(path, _ => null);
        Check(local.ApiKey == "local-key" && local.DiscordToken == "local-token" && local.ApiUrl.AbsoluteUri == "http://localhost:3000/api/");
        var overridden = Bootstrap.Load(path, key => key == "PLATFORM_API_KEY" ? "exported-key" : null);
        Check(overridden.ApiKey == "exported-key" && !overridden.ToString().Contains("exported-key"));
        await File.WriteAllTextAsync(path, "PLATFORM_API_KEY='private-broken\n");
        var error = await Throws<InvalidOperationException>(() => { Bootstrap.Load(path, _ => null); return Task.CompletedTask; });
        Check(!error.Message.Contains("private-broken"));
    } finally { File.Delete(path); }
});

Test("owner rank sync adds desired role and removes old role while nickname is reported skipped", async () => {
    using var f = new Fixture(); f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], RankRoleSync = true, NicknameSync = true } }; await f.Ready();
    var linked = new DiscordMember { Id = 1, UserId = 2, DiscordId = Fixture.Member, Username = "Owner", NameRevision = 1, UserRank = Wire.Element(new { currentRank = new { id = 2, name = "Corporal", abbreviation = "Cpl" }, retired = false }) };
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1], Nickname = "Existing owner name", IsOwner = true };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { linked } : path.StartsWith("ranks/discord-roles") ? new[] { new { rankId = 1, discordRoleId = Fixture.Role1 }, new { rankId = 2, discordRoleId = Fixture.Role2 } } : new { };
    await f.Roles.Sync(Fixture.Member, "owner-sync", default);
    Check(f.Discord.Users[Fixture.Member].Roles.SequenceEqual([Fixture.Role2]));
    Check(f.Discord.Users[Fixture.Member].Nickname == "Existing owner name" && !f.Discord.Calls.Any(c => c.StartsWith("nickname:")));
    Check(!(await f.Store.Read()).NicknameEchoes.ContainsKey(Fixture.Member));
    var reports = f.Website.Requests.Where(r => r.Path == "discord/operations").ToArray();
    Check(reports.Any(r => r.Body.Text("kind") == "rank.sync" && r.Body.Text("status") == "succeeded"));
    Check(reports.Any(r => r.Body.Text("kind") == "nickname.sync" && r.Body.Text("status") == "skipped" && !r.Body.TryGetProperty("errorCode", out _)));
});

Test("rejected legacy owner skip report recovers without changing its event identity", async () => {
    using var f = new Fixture(); await f.Ready();
    var payload = Wire.Element(new { eventId = "name:legacy-owner", guildId = Fixture.Guild, configRevision = 7, kind = "nickname.sync", status = "skipped", attempts = 1, occurredAt = f.Clock.GetUtcNow(), memberId = Fixture.Member, errorCode = "server_owner" });
    var work = new JournalEntry("report:name:legacy-owner", "report", payload);
    await f.Store.Put(work);
    f.Website.Handler = (_, path, body, _) => {
        if (path == "discord/operations") {
            var report = Wire.Element(body!);
            if (report.Text("status") != "failed" && report.TryGetProperty("errorCode", out _)) throw new ApiFailure(422, "validation_failed", null);
        }
        return new { };
    };
    await f.Roles.ReplayReport(work, default);
    var saved = (await f.Store.Read()).Work[work.Id];
    Check(saved.Phase == "done" && saved.Payload.Text("eventId") == payload.Text("eventId"));
    Check(saved.Payload.GetProperty("occurredAt").GetDateTimeOffset() == payload.GetProperty("occurredAt").GetDateTimeOffset());
    Check(!saved.Payload.TryGetProperty("errorCode", out _));
});

Test("thread discovery deduplicates active and archived threads including forum posts", async () => {
    var source = new FakeThreadSource((parent, list) => list == ThreadList.Active ? [new("thread-shared", "active", true)] : list == ThreadList.PublicArchived ? [new("thread-shared", "duplicate", true), new(parent.Id + "-archive", "archived", true)] : [new("private", "private", true)]);
    var result = await ThreadCoverage.Discover([new("text", "text", true)], [new("text", true, true, true), new("forum", true, true, false)], source, default);
    Check(result.Channels.Length == 5 && result.Issues.Length == 0);
    Check(source.Calls.Contains(("text", ThreadList.PrivateArchived)) && !source.Calls.Any(c => c.Parent == "forum" && c.List == ThreadList.PrivateArchived));
});
Test("limited private thread access and discovery failure leave other threads discoverable", async () => {
    var source = new FakeThreadSource((parent, list) => {
        if (parent.Id == "broken") throw new ActionFailure("permission_denied");
        return list == ThreadList.JoinedPrivateArchived ? [new("joined-private", "joined", true)] : [];
    });
    var result = await ThreadCoverage.Discover([], [new("unreadable", false, false, true), new("broken", true, true, false), new("visible", true, false, true)], source, default);
    Check(result.Channels.Single().Id == "joined-private");
    Check(result.Issues.Any(i => i.Code == "private_thread_coverage_limited") && result.Issues.Any(i => i.Code == "thread_discovery_failed") && result.Issues.Any(i => i.Code == "history_permission_missing"));
    Check(!source.Calls.Any(c => c.Parent == "unreadable"));
});
Test("thread discovery bounds large streams and propagates cancellation", async () => {
    var source = new FakeThreadSource((_, list) => list == ThreadList.Active ? Enumerable.Range(0, 1100).Select(i => new InventoryItem("thread-" + i, "thread", true)).ToArray() : []);
    var result = await ThreadCoverage.Discover([], [new("parent", true, true, false)], source, default);
    Check(result.Channels.Length == ThreadCoverage.StreamLimit && result.Issues.Any(i => i.Code == "thread_discovery_limit"));
    using var stop = new CancellationTokenSource(); stop.Cancel();
    await Throws<OperationCanceledException>(() => ThreadCoverage.Discover([], [new("parent", true, true, false)], source, stop.Token));
});
Test("thread write permissions require thread sending and preserve archived state", () => {
    Check(ThreadCoverage.CanWrite(true, true, false, false, false, false, false));
    Check(!ThreadCoverage.CanWrite(true, false, false, false, true, false, true));
    Check(!ThreadCoverage.CanWrite(true, true, true, false, true, false, true));
    Check(!ThreadCoverage.CanWrite(true, true, false, true, false, false, true));
    Check(!ThreadCoverage.CanWrite(true, true, false, false, false, true, false));
    Check(ThreadCoverage.CanWrite(true, true, false, false, false, true, true));
    Check(ThreadCoverage.CanWrite(true, true, false, true, true, true, false));
    return Task.CompletedTask;
});
Test("thread cleanup captures before delete and reports incomplete discovery without touching newer content", async () => {
    using var f = new Fixture(); await f.Ready();
    const string thread = "100000000000000080";
    f.Discord.Coverage = new([new(thread, "archived-thread", true), new(thread, "duplicate", true)], [new("private_thread_coverage_limited", "warning", ResourceId: Fixture.Channel)]);
    var valid = new MessageState("100000000000000091", thread, Fixture.Member, "thread evidence", f.Clock.Now.AddMinutes(-5), []);
    var newer = valid with { Id = "100000000000000092", SentAt = f.Clock.Now.AddMinutes(1) };
    var old = valid with { Id = "100000000000000093", SentAt = f.Clock.Now.AddMinutes(-31) };
    f.Discord.Messages[valid.Id] = valid; f.Discord.Messages[newer.Id] = newer; f.Discord.Messages[old.Id] = old;
    f.Website.Handler = (_, path, _, _) => { if (path == "discord/evidence") Check(f.Discord.Messages.ContainsKey(valid.Id)); return new { }; };
    using var http = new HttpClient(new StaticHttp());
    var complete = await new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Cleanup(new() { Id = 1, MemberId = Fixture.Member, GuildId = Fixture.Guild, OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings }, default);
    Check(!complete && !f.Discord.Messages.ContainsKey(valid.Id) && f.Discord.Messages.ContainsKey(newer.Id) && f.Discord.Messages.ContainsKey(old.Id));
    Check(f.Website.Requests.Count(r => r.Path == "discord/evidence") == 1);
    Check(f.Website.Requests.Last().Body.GetProperty("cleanup").Number("failed") == 1);
    Check((await f.Store.Read()).Work.ContainsKey("cleanup:1"));
});

Test("preflight checks website and Discord without writes or recovery state changes", async () => {
    using var f = new Fixture(); await f.Ready();
    f.Discord.Inventory = f.Discord.Inventory with { Permissions = [new("roles.manage", true), new("members.nickname", true), new("members.ban", true), new("members.timeout", true)] };
    var before = await File.ReadAllTextAsync(Path.Combine(f.DirectoryPath, "recovery.json"));
    var start = f.Website.Requests.Count; using var output = new StringWriter();
    var result = await new Preflight(f.Website, _ => Task.FromResult<IDiscord>(f.Discord)).Run(output, default);
    Check(result == 0 && output.ToString().Contains("preflight_passed"));
    Check(output.ToString().Contains("fetching_configuration") && output.ToString().Contains("checking_inventory"));
    Check(f.Website.Requests.Skip(start).All(r => r.Method == "GET") && f.Discord.Calls.Count == 0);
    Check(await File.ReadAllTextAsync(Path.Combine(f.DirectoryPath, "recovery.json")) == before);
    Check(f.Website.Requests.Skip(start).Count(r => r.Path.StartsWith("events?")) == 5);
});
Test("preflight identifies role hierarchy and required permission failures", async () => {
    using var f = new Fixture();
    f.Website.Handler = (_, path, _, _) => path == "discord/config" ? f.Snapshot : path.StartsWith("ranks/discord-roles") ? new[] { new { rankId = 1, discordRoleId = "100000000000000029" } } : new { };
    f.Discord.Inventory = f.Discord.Inventory with { Roles = [new("100000000000000029", "secret role name", false)] };
    using var output = new StringWriter();
    Check(await new Preflight(f.Website, _ => Task.FromResult<IDiscord>(f.Discord)).Run(output, default) == 1);
    Check(output.ToString().Contains("rank_role_unmanageable") && output.ToString().Contains("required_permission_missing"));
    Check(!output.ToString().Contains("secret role name") && f.Discord.Calls.Count == 0);
});
Test("preflight stops before Discord for invalid config and hides exception messages", async () => {
    using var f = new Fixture(); var connected = false;
    f.Website.Handler = (_, _, _, _) => throw new InvalidOperationException("private-response-body-and-token");
    using var output = new StringWriter();
    var result = await new Preflight(f.Website, _ => { connected = true; return Task.FromResult<IDiscord>(f.Discord); }).Run(output, default);
    Check(result == 1 && !connected && !output.ToString().Contains("private-response"));
});
Test("preflight reports denied gateway intents and propagates cancellation", async () => {
    using var f = new Fixture(); using var output = new StringWriter();
    var check = new Preflight(f.Website, _ => throw new Discord.Net.WebSocketClosedException(4014, "private raw SDK message"));
    Check(await check.Run(output, default) == 1 && output.ToString().Contains("discord_privileged_intents_denied") && !output.ToString().Contains("private raw"));
    using var stop = new CancellationTokenSource(); stop.Cancel();
    await Throws<OperationCanceledException>(() => check.Run(output, stop.Token));
});
Test("bootstrap diagnostics identify missing field without echoing values", async () => {
    var error = await Throws<BootstrapFailure>(() => { Bootstrap.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), _ => null); return Task.CompletedTask; });
    Check(error.Field == "PLATFORM_API_URL");
    using var output = new StringWriter(); Diagnostics.Write(output, "bootstrap", Diagnostics.Failure(error));
    Check(output.ToString().Contains("bootstrap_missing_value") && output.ToString().Contains("PLATFORM_API_URL"));
    Diagnostics.Write(output, "startup", Diagnostics.Failure(new Exception("token=private-value")));
    Check(!output.ToString().Contains("private-value"));
});

JsonElement SignupSlot(int id, int squad = 1, int current = 0, bool allowed = true, string? name = null) =>
    Wire.Element(new {
        slotId = id, slotName = name ?? $"Role {id}", squadId = squad, squadName = $"Squad {squad}",
        signupCount = 1, capacity = id == 1 ? null : (int?)2, allowed, temporary = id == 3,
        reasons = allowed ? [] : new[] { new { message = "Training required." } },
        currentSignup = current == 0 ? null : new { id = 31, slotId = current }
    });
Discord.ButtonComponent[] Buttons(SignupView view) => view.Controls!.Components.OfType<Discord.ActionRowComponent>()
    .SelectMany(row => row.Components).OfType<Discord.ButtonComponent>().ToArray();

Test("signup picker pages squads, marks current slot and returns to the right page", async () => {
    using var f = new Fixture(); await f.Ready();
    var flow = new SignupFlow(new(f.Website, f.Store, f.Config));
    var rows = Enumerable.Range(1, 25).Select(n => SignupSlot(100 + n, n, 1))
        .Concat(Enumerable.Range(1, 11).Select(n => SignupSlot(n, 26, 1, n != 2))).ToArray();
    f.Website.Handler = (_, _, _, _) => rows;
    Task<SignupView> Open(string action, string? selected = null) => flow.Handle("1", Fixture.Member, 2, action.Split(':'), selected, default);
    Check(Buttons(await Open("signup:2")).Single().CustomId == "signup:2:1");
    var squads = await Open("signup:2:1");
    var menu = (Discord.SelectMenuComponent)((Discord.ActionRowComponent)squads.Controls!.Components.First()).Components.First();
    Check(menu.Options.Single().Description == "9 roles available · Your squad");
    var page = await Open("squad:2", "26");
    Check(page.Text.Contains("1 joined · Your slot") && page.Text.Contains("Training required.") && page.Text.Contains("1/2 · Temporary access"));
    var buttons = Buttons(page);
    Check(buttons[0].IsDisabled && buttons[1].IsDisabled && !buttons[2].IsDisabled);
    Check(buttons[2].CustomId == "slot:2:3:31:1" && buttons[10].CustomId == "signup:2:1");
    Check((await Open(buttons.Last().CustomId)).Text.Contains("Role 11"));
    rows = [SignupSlot(1)];
    Check((await Open("slots-page:2:26:1")).Text.Contains("no longer listed"));
    Check((await Open("slots-page:2:1:99")).Text.Contains("Role 1"));
    rows = [];
    Check((await Open("signup:2")).Text.Contains("No slots"));
});
Test("signup rechecks eligibility and binds moves to the previously displayed signup", async () => {
    using var f = new Fixture(); await f.Ready();
    var flow = new SignupFlow(new(f.Website, f.Store, f.Config));
    int current = 0; bool allowed = true;
    f.Website.Handler = (method, _, _, _) => method == HttpMethod.Get
        ? new[] { SignupSlot(1, current: current), SignupSlot(2, current: current, allowed: allowed) } : new { id = 31 };
    int sequence = 0;
    Task<SignupView> Click(string action) => flow.Handle((100000000000000010L + ++sequence).ToString(), Fixture.Member, 2, action.Split(':'), null, default);
    Check((await Click("slot:2:1:0:0")).Text.Contains("Signed up for **Squad 1 · Role 1**"));
    current = 1;
    Check((await Click("slot:2:2:0:0")).Text.Contains("changed"));
    await Click("slot:2:1:31:1");
    allowed = false;
    Check((await Click("slot:2:2:31:1")).Text.Contains("Training required."));
    allowed = true;
    Check((await Click("slot:2:2:31:1")).Text.Contains("Moved from"));
    var writes = f.Website.Requests.Where(r => r.Path.EndsWith("/signup")).ToArray();
    Check(writes.Length == 2 && writes[0].Method == "POST" && !writes[0].Body.TryGetProperty("signupId", out _));
    Check(writes[1].Method == "PATCH" && writes[1].Body.Number("signupId") == 31 && writes[1].Body.Number("slotId") == 2);
});
Test("cancellation requires confirmation and refuses stale confirmations after a move", async () => {
    using var f = new Fixture(); await f.Ready();
    var flow = new SignupFlow(new(f.Website, f.Store, f.Config));
    int current = 1;
    f.Website.Handler = (method, _, _, _) => method == HttpMethod.Get ? new[] { SignupSlot(current, current: current) } : new { };
    Task<SignupView> Click(string action) => flow.Handle("100000000000000050", Fixture.Member, 2, action.Split(':'), null, default);
    var prompt = Buttons(await Click("cancel:2"));
    await Click(prompt[0].CustomId);
    current = 2;
    Check((await Click(prompt[1].CustomId)).Text.Contains("Nothing was cancelled"));
    Check(!f.Website.Requests.Any(r => r.Method == "DELETE"));
    await Click(Buttons(await Click("cancel:2"))[1].CustomId);
    Check(f.Website.Requests.Single(r => r.Method == "DELETE").Body.Number("signupId") == 31);
});
Test("announcement timestamps support overnight, partial and missing schedules", () => {
    var overnight = Schedule.Describe(Wire.Element(new { eventDate = "1970-01-01", startTime = "23:00", endTime = "01:00" }));
    Check(overnight == "Starts <t:82800:F> (<t:82800:R>)\nEnds <t:90000:F>");
    Check(Schedule.Describe(Wire.Element(new { endsAtUtc = "1970-01-01T04:00:00+02:00" })) == "Ends <t:7200:F>");
    Check(Schedule.Describe(Wire.Element(new { eventDate = "2026-10-04" })) == "4 Oct 2026 · Time pending");
    Check(Schedule.Describe(Wire.Element(new { })) == "Schedule pending");
    return Task.CompletedTask;
});
Test("default welcome omits unset links and renders custom placeholders once", async () => {
    using var f = new Fixture();
    var settings = f.Snapshot.Settings;
    var plain = WelcomeMessage.Render(settings, Fixture.Member, "Guild");
    Check(plain.Contains("the recruitment team will") && plain.EndsWith("introduction.") && !plain.Contains("Visit"));
    var rules = settings with { RulesChannelId = Fixture.Channel };
    Check(WelcomeMessage.Render(rules, Fixture.Member, "Guild").EndsWith($"Rules: <#{Fixture.Channel}>"));
    var guide = settings with { GuidebookUrl = "https://website.invalid/guide" };
    Check(WelcomeMessage.Render(guide, Fixture.Member, "Guild").EndsWith("[Guidebook](https://website.invalid/guide)"));
    var custom = rules with { WelcomeTemplate = "{server} {rules_channel}" };
    Check(WelcomeMessage.Render(custom, Fixture.Member, "{rules_channel}") == $"{{rules_channel}} <#{Fixture.Channel}>");
    var empty = await Throws<ActionFailure>(() => Task.FromResult(WelcomeMessage.Render(settings with { WelcomeTemplate = "{rules_channel}" }, Fixture.Member, "Guild")));
    Check(empty.Code == "welcome_empty");
    var longText = string.Concat(Enumerable.Repeat("{server}", 30));
    var large = await Throws<ActionFailure>(() => Task.FromResult(WelcomeMessage.Render(settings with { WelcomeTemplate = longText }, Fixture.Member, new string('A', 80))));
    Check(large.Code == "welcome_too_long");
});
Test("shared message cards cover posts, private replies and alerts while preserving mission artwork", () => {
    using var f = new Fixture();
    var settings = f.Snapshot.Settings with {
        WelcomeThumbnailUrl = "https://example.invalid/logo.png", WelcomeBannerUrl = "https://example.invalid/banner.jpg"
    };
    var style = MessageCard.From(settings);
    Check(MessageCard.Welcome(settings).Build("Welcome").Image?.Url == settings.WelcomeBannerUrl);
    var post = style.Post("**Training scheduled**", "notification:example");
    var channel = DiscordNetAdapter.BuildEmbed(post);
    var direct = style.Build("**Training scheduled**");
    Check(channel.Description == direct.Description && post.Content == "" && direct.Footer == null);
    Check(channel.Thumbnail?.Url == settings.WelcomeThumbnailUrl && direct.Thumbnail?.Url == settings.WelcomeThumbnailUrl);
    Check(channel.Image == null && direct.Image == null);
    Check(DiscordNetAdapter.BuildEmbed(Moderation.LogMessage(1, settings)).Image == null);
    Check(channel.Color == direct.Color && channel.Footer?.Text == post.Marker);
    var offline = MessageCard.From(null).Build("Unavailable");
    Check(offline.Image == null && offline.Thumbnail == null && offline.Color == direct.Color);
    var mission = DiscordNetAdapter.BuildEmbed(post with { OrbatId = 7, Image = [1], ImageName = "roster.png", Signup = true });
    Check(mission.Image?.Url == "attachment://roster.png" && mission.Thumbnail == null && mission.Color == null);
    Check(mission.Fields.Single().Name == "Participation");
    return Task.CompletedTask;
});
Test("welcome images use the card body and only ping included mentions on live joins", async () => {
    using var f = new Fixture();
    const string logo = "https://example.invalid/logo.png", banner = "https://example.invalid/banner.jpg";
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with {
        WelcomeThumbnailUrl = logo, WelcomeBannerUrl = banner, WelcomeTemplate = "Welcome {member}!",
        RecruiterRoleId = "100000000000000025", WelcomeReturning = true
    } };
    await f.Ready();
    foreach (var preview in new[] { true, false }) {
        var id = preview ? "welcome-test:9" : "welcome:back";
        await f.Roles.Welcome(new(id, "welcome", Wire.Element(new { member = Fixture.Member, returning = !preview })), default, preview);
        var message = f.Discord.Outgoing.Last();
        var embed = DiscordNetAdapter.BuildEmbed(message);
        Check(message.Content == (preview ? "" : $"<@{Fixture.Member}>"));
        Check(embed.Description == $"Welcome <@{Fixture.Member}>!" && embed.Footer?.Text == id);
        Check(embed.Thumbnail?.Url == logo && embed.Image?.Url == banner && embed.Color?.RawValue == 0x43A55C);
        Check(DiscordNetAdapter.BuildEmbed(message with { Card = new(logo, "") }).Image == null);
        Check(DiscordNetAdapter.BuildEmbed(message with { Card = new("", banner) }).Thumbnail == null);
    }
});
Test("test welcome is silent and labeled while normal joins retain configured mentions", async () => {
    using var f = new Fixture();
    const string recruiter = "100000000000000025";
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { RecruiterRoleId = recruiter } };
    await f.Ready();
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, new(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks), new(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock) { TestMemberIdProvider = () => Fixture.Member };
    JournalEntry Command(int id) => new($"command:{id}", "command", Wire.Element(new DiscordClaimedCommand { Id = id, Generation = 1, ClaimToken = "stable", Kind = "welcome.test", Payload = Wire.Element(new { }) }));
    await executor.Run(Command(55), default);
    var preview = f.Discord.Outgoing.Single();
    Check(preview.Title == "Welcome test" && !preview.MentionEveryone && preview.MentionUsers.Length == 0 && preview.MentionRoles.Length == 0);
    await f.Roles.Join(Fixture.Member, "real-join", default);
    await f.Roles.Welcome((await f.Store.Read()).Work["welcome:real-join"], default);
    var actual = f.Discord.Outgoing.Last();
    Check(actual.Title == null && actual.Summary == preview.Summary && preview.Content == "" && actual.Content == $"<@{Fixture.Member}> <@&{recruiter}>" && actual.MentionUsers.Single() == Fixture.Member && actual.MentionRoles.Single() == recruiter);
    f.Snapshot = f.Snapshot with { Revision = 8, Settings = f.Snapshot.Settings with { WelcomeEnabled = false } };
    await f.Config.Verify(default);
    await executor.Run(Command(56), default);
    Check((await f.Store.Read()).Work["command:56"].Result!.Value.Text("errorCode") == "feature_disabled" && f.Discord.Outgoing.Count == 2);
});
Test("join retries observe the longest service wait across roles and restart", async () => {
    using var f = new Fixture(); await f.Ready();
    f.Discord.RoleWaits[Fixture.Role1] = TimeSpan.FromSeconds(110);
    f.Discord.RoleWaits[Fixture.Role2] = TimeSpan.FromSeconds(60);
    await f.Roles.Join(Fixture.Member, "retry-wait", default);
    async Task Run() => await f.Roles.AssignJoin((await f.Store.Read()).Work["join:retry-wait"], default);
    await Run();
    Check((await f.Store.Read()).Work["join:retry-wait"].Due == f.Clock.Now.AddSeconds(110));
    await f.Restart(); f.Clock.Advance(109); await Run();
    Check(f.Discord.Calls.Count(c => c.StartsWith("role:")) == 2);
    f.Discord.RoleWaits.Clear(); f.Clock.Advance(1); await Run();
    Check((await f.Store.Read()).Work["join:retry-wait"].Phase == "done");
});
Test("single-choice validates both roles before changes and skips redundant writes", async () => {
    using var f = new Fixture();
    var menu = new RoleMenu("games", "Games", "", Fixture.Channel, true, [new("1", "one", Fixture.Role1), new("2", "two", Fixture.Role2)]);
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], Menus = [Wire.Element(menu)] } };
    await f.Ready();
    const string message = "100000000000000099";
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1] };
    bool protectOld = false;
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/menu-messages") ? new[] { new { menuId = "games", channelId = Fixture.Channel, messageId = message } }
        : protectOld && path.StartsWith("ranks/") ? new[] { new { discordRoleId = Fixture.Role1 } } : Array.Empty<object>();
    Task Select(string emoji, string key) => f.Roles.Reaction(Fixture.Member, Fixture.Channel, message, emoji, true, key, default);
    f.Discord.UnsafeRole = id => id == Fixture.Role2;
    Check((await Throws<ActionFailure>(() => Select("2", "unsafe-new"))).Code == "role_unsafe");
    f.Discord.UnsafeRole = null; protectOld = true;
    Check((await Throws<ActionFailure>(() => Select("2", "protected-old"))).Code == "protected_menu_role");
    protectOld = false;
    await Select("1", "same-choice");
    Check(f.Discord.Users[Fixture.Member].Roles.Single() == Fixture.Role1 && !f.Discord.Calls.Any(c => c.StartsWith("role:")));
});
DiscordMember RankedMember(string name) => new() {
    Id = 1, UserId = 2, DiscordId = Fixture.Member, Username = name, NameRevision = 8,
    UserRank = Wire.Element(new { currentRank = new { id = 2, name = "Corporal", abbreviation = "Cpl" }, retired = false })
};

Test("nickname formatting preserves suffix, whole emoji and unrelated name text", () => {
    var linked = RankedMember(new string('x', 25) + "👩‍🚀Raven");
    Check(Nicknames.Render("{name} [{rank}]", linked) == new string('x', 25) + " [Cpl]");
    Check(Nicknames.Render("[{rank}] {name}", linked with { Username = "Alex", UserRank = null }) == "Alex");
    var ranks = new[] { Wire.Element(new { rank = new { abbreviation = "Pvt" } }) };
    Check(Nicknames.EditedName("[{rank}] {name}", linked, ranks, "[Pvt] Raven", null) == "Raven");
    Check(Nicknames.EditedName("[{rank}] {name}", linked, ranks, "[Clan] Raven", null) == "[Clan] Raven");
    Check(Nicknames.EditedName("{name} [{rank}]", linked, ranks, "Raven [Cpl]", null) == "Raven");
    return Task.CompletedTask;
});
Test("removing or changing a managed prefix never imports a shortened name", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { NicknameSync = true, DefaultRoleIds = [] } };
    var linked = RankedMember(new string('A', 50));
    f.Website.Handler = (_, path, _, _) => path == "discord/config" ? f.Snapshot :
        path.StartsWith("ranks/") ? new[] { new { rankId = 1, discordRoleId = Fixture.Role1, rank = new { abbreviation = "Pvt" } } } :
        path.StartsWith("discord/members") ? new[] { linked } : new { };
    await f.Ready();
    await f.Roles.Sync(Fixture.Member, "long-name", default);
    var display = f.Discord.Users[Fixture.Member].Nickname!;
    var shortened = display[6..];
    foreach (var prefix in new[] { "", "[Pvt] " }) {
        var edited = prefix + shortened;
        f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Nickname = edited };
        await f.Roles.NicknameChanged(Fixture.Member, edited, "restore-" + prefix.Length, default, 8, 2);
        Check(f.Discord.Users[Fixture.Member].Nickname == display);
    }
    Check(!f.Website.Requests.Any(r => r.Method == "PATCH"));
    Check((await f.Store.Read()).AcceptedNames[Fixture.Member] == linked.Username);
});
Test("queued nickname edits bind to the original website user across relinking and restart", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { NicknameSync = true } };
    await f.Ready();
    var linked = RankedMember("Alex");
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { linked } : new { };
    await f.Roles.Sync(Fixture.Member, "original", default);
    await f.Restart();
    linked = linked with { Id = 3, UserId = 4, Username = "New member" };
    await f.Roles.NicknameChanged(Fixture.Member, "Old edit", "stale-link", default, 8, 2);
    Check(f.Discord.Users[Fixture.Member].Nickname == "[Cpl] New member");
    await f.Roles.NicknameChanged(Fixture.Member, "Older edit", "after-refresh", default, 8, 2);
    await f.Roles.NicknameChanged(Fixture.Member, "Legacy edit", "legacy", default, 8);
    Check(!f.Website.Requests.Any(r => r.Method == "PATCH"));
    f.Website.Handler = (_, _, _, _) => Array.Empty<object>();
    await f.Roles.Sync(Fixture.Member, "unlinked", default);
    var state = await f.Store.Read();
    Check(!state.LinkedUserIds.ContainsKey(Fixture.Member) && !state.NameRevisions.ContainsKey(Fixture.Member)
        && !state.AcceptedNames.ContainsKey(Fixture.Member) && !state.NicknameEchoes.ContainsKey(Fixture.Member));
});
Test("rapid nickname edits submit only the latest base name and ignore bot echoes", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { NicknameSync = true } };
    await f.Ready();
    var linked = RankedMember("Alex");
    f.Website.Handler = (method, path, body, _) => {
        if (method == HttpMethod.Patch) {
            linked = linked with { Username = Wire.Element(body!).Text("username"), NameRevision = 9 };
            return new { };
        }
        return path.StartsWith("discord/members") ? new[] { linked } : new { };
    };
    await f.Roles.Sync(Fixture.Member, "start", default);
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock);
    var announcements = new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, announcements, moderation, new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    var runtime = new BotRuntime(f.Website, f.Discord, f.Store, f.Config, f.Roles, moderation, announcements, executor, new(f.Website, f.Store), new(f.Discord, f.Store, Fixture.Member, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    Task Edit(string id, string nickname) => runtime.Queue("gateway.nickname", new { member = Fixture.Member, guild = Fixture.Guild, nickname }, id);
    await Edit("echo", "[Cpl] Alex");
    await Edit("earlier", "Raven");
    await Edit("later", "[Cpl] Falcon");
    await Edit("late-echo", "[Cpl] Alex");
    await f.Config.Heartbeat(default);
    Check(f.Website.Requests.Last().Body.GetProperty("diagnostics").Number("pendingCount") == 1);
    var work = (await f.Store.Read()).Work;
    Check(!work.ContainsKey("echo") && !work.ContainsKey("late-echo") && work["earlier"].Phase == "superseded" && work["later"].Phase == "pending");
    foreach (var id in new[] { "earlier", "later" }) {
        var edit = work[id].Payload;
        await f.Roles.NicknameChanged(Fixture.Member, edit.Text("nickname"), id, default, edit.Number("observedRevision"), edit.Number("observedUserId"));
    }
    var change = f.Website.Requests.Single(r => r.Method == "PATCH");
    Check(change.Body.Text("username") == "Falcon" && change.Body.Number("nameRevision") == 8);
    Check(f.Discord.Users[Fixture.Member].Nickname == "[Cpl] Falcon" && (await f.Store.Read()).NameRevisions[Fixture.Member] == 9);
});
Test("missing role mapping keeps existing roles while updating the nickname", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { NicknameSync = true, RankRoleSync = true, DefaultRoleIds = [] } };
    await f.Ready();
    f.Discord.Users[Fixture.Member] = f.Discord.Users[Fixture.Member] with { Roles = [Fixture.Role1] };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { RankedMember("Alex") } :
        path.StartsWith("ranks/") ? new[] { new { rankId = 1, discordRoleId = Fixture.Role1 } } : new { };
    var failure = await Throws<ActionFailure>(() => f.Roles.Sync(Fixture.Member, "missing-rank", default));
    Check(failure.Code == "rank_mapping_missing");
    var user = f.Discord.Users[Fixture.Member];
    Check(user.Roles.Single() == Fixture.Role1 && user.Nickname == "[Cpl] Alex");
});
Test("ORBAT notifications isolate blocked DMs and replay neither mentions nor successful DMs", async () => {
    using var f = new Fixture(); await f.Ready();
    var first = RankedMember("First");
    var second = first with { UserId = 3, DiscordId = "100000000000000004" };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("discord/members") ? new[] { first, second } :
        new { orbatAnnouncements = true, dmEnabled = true, channelMentionsEnabled = true };
    f.Discord.DmFailure = member => member == first.DiscordId ? new ActionFailure("permission_denied") : null;
    var notice = new JournalEntry("personal-orbat:8", "notify.orbat", Wire.Element(new { commandId = 8, channelId = Fixture.Channel, orbatId = 7 }));
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    await notifications.Orbat(notice, default);
    Check(f.Discord.Calls.Count == 0);
    await f.Store.Put(new("command:8", "command", Wire.Element(new { kind = "announcement.reping" }), "done"));
    await notifications.Orbat(notice, default);
    await f.Restart();
    await new Notifications(f.Website, f.Discord, f.Store, f.Config).Orbat(notice, default);
    Check(f.Discord.DirectMessages.Single().Member == second.DiscordId);
    Check(f.Discord.DirectMessages.Single().Content.Contains("ORBAT reminder") && f.Discord.DirectMessages.Single().Content.Contains("/orbats/7"));
    Check(f.Discord.Outgoing.Count == 2 && f.Discord.Outgoing.All(m => m.MentionUsers.Length == 1 && !m.MentionEveryone && m.MentionRoles.Length == 0));
    Check(f.Discord.Calls.Count(c => c.StartsWith("dm:")) == 2);
    Check((await f.Store.Read()).Work.Values.Single(w => w.Phase == "failed").ErrorCode == "permission_denied");
});
Test("notifications retry definite refusals, recheck preferences and suppress ambiguous repeats", async () => {
    using var f = new Fixture(); await f.Ready();
    var enabled = true;
    f.Website.Handler = (_, _, _, _) => new { promotionAnnouncements = enabled, dmEnabled = true };
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    Task Send(string key) => notifications.Deliver(key, RankedMember("Alex"), "promotionAnnouncements", "notice", null, null, default);
    f.Discord.DmFailure = _ => new ActionFailure("discord_rate_limit", true);
    await Throws<ActionFailure>(() => Send("confirmed"));
    f.Discord.DmFailure = null;
    enabled = false; await Send("confirmed"); Check(f.Discord.DirectMessages.Count == 0);
    enabled = true; await Send("confirmed"); await Send("confirmed");
    Check(f.Discord.DirectMessages.Count == 1);
    f.Discord.DmFailure = _ => new ActionFailure("discord_timeout", true, uncertain: true);
    await Send("unknown"); await Send("unknown");
    Check(f.Discord.Calls.Count(c => c.StartsWith("dm:")) == 3);
    Check((await f.Store.Read()).Work.Values.Any(w => w.ErrorCode == "delivery_uncertain"));
});
Test("promotion DM requires matching user, current rank, promotion event and method", async () => {
    using var f = new Fixture(); await f.Ready();
    var member = RankedMember("Alex");
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    var dm = false;
    f.Website.Handler = (_, _, _, _) => new { dmEnabled = dm, promotionAnnouncements = true, channelMentionsEnabled = true };
    Task Promote(string key, int userId, int newRankId, string changeType) => notifications.Promotion(key,
        new("8", "user.rank_changed", f.Clock.Now, Wire.Element(new { discordUserId = member.DiscordId, userId, newRankId, changeType })), member, default);
    await Promote("disabled", 2, 2, "promotion");
    dm = true;
    await Promote("stale", 2, 1, "promotion");
    await Promote("relinked", 5, 2, "promotion");
    await Promote("adjusted", 2, 2, "correction");
    await Promote("correct", 2, 2, "promotion");
    Check(f.Discord.Outgoing.Count == 0 && f.Discord.DirectMessages.Single().Content.Contains("Corporal"));
});
Test("reminders handle nullable requests, roster growth, reschedules and opt-outs", async () => {
    using var f = new Fixture(); await f.Ready();
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    var first = RankedMember("Alex");
    var second = first with { UserId = 3, DiscordId = "100000000000000004" };
    var startsAt = f.Clock.Now.AddHours(6);
    var subscribed = false;
    var status = "scheduled";
    object Attendee(int id, int userId, int? trainingRequestId, string status = "scheduled") => new { id, userId, trainingRequestId, status, notes = "private-note" };
    f.Website.Handler = (_, path, _, _) => path.StartsWith("training-sessions/") ? new {
        id = 7, startsAt, status, durationMinutes = 90, updatedAt = f.Clock.Now, specialInstructions = "private-instructions",
        training = new { name = "Navigation" }, attendees = new[] { Attendee(1, 2, null), Attendee(2, 3, 5), Attendee(3, 2, null, "cancelled") }
    } : path.StartsWith("discord/members") ? new[] { first, second } :
        path.StartsWith("training-requests/") ? new { discordEnabled = subscribed } : new { trainingReminders = true, dmEnabled = true };
    Task Remind(string id, int reminderRosterId, DateTimeOffset start) => notifications.Training(new(id, "training.reminder_due", f.Clock.Now,
        Wire.Element(new { sessionId = 7, reminderRosterId, startsAt = start })), f.Clock, default);
    await Remind("17", 1, startsAt);
    Check(f.Discord.DirectMessages.Single().Content.Contains("/profile?tab=trainings") && !f.Website.Requests.Any(r => r.Path.StartsWith("training-requests/")));
    await Remind("18", 2, startsAt);
    Check(f.Discord.DirectMessages.Count == 1);
    subscribed = true;
    await Remind("19", 3, startsAt);
    Check(f.Discord.DirectMessages.Count == 2 && f.Discord.DirectMessages.Last().Content.Contains("/trainings/requests/5"));
    Check(f.Discord.DirectMessages.All(m => m.Content.Contains("Navigation") && m.Content.Contains("90 min") && m.Content.Contains("<t:") && !m.Content.Contains("private-")));
    var old = startsAt; startsAt = startsAt.AddHours(1);
    await Remind("20", 3, old);
    status = "cancelled"; await Remind("21", 3, startsAt);
    status = "scheduled"; await Remind("22", 3, startsAt);
    Check(f.Discord.DirectMessages.Count == 4);
    startsAt = f.Clock.Now.AddMinutes(-1); await Remind("23", 3, startsAt);
    startsAt = f.Clock.Now.AddDays(2); await Remind("24", 3, startsAt);
    Check(f.Discord.DirectMessages.Count == 4);
});
Test("training event types respect independent preferences and skip obsolete versions", async () => {
    using var f = new Fixture(); await f.Ready();
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    var status = "scheduled";
    var stamp = f.Clock.Now;
    var scheduled = false;
    var attendeeStatus = "scheduled";
    f.Website.Handler = (_, path, _, _) => path.StartsWith("training-sessions/") ? new {
        id = 7, status, startsAt = f.Clock.Now.AddHours(2), updatedAt = stamp, cancelledAt = stamp,
        training = new { name = "Navigation" }, attendees = new[] { new { userId = 2, status = attendeeStatus, updatedAt = stamp, trainingRequestId = (int?)null } }
    } : path.StartsWith("discord/members") ? new[] { RankedMember("Alex") } :
        new { dmEnabled = true, trainingScheduled = scheduled, trainingUpdated = true, trainingCancelled = true };
    Task Process(string type, int offset = 0) => notifications.Training(new("28", type, stamp,
        Wire.Element(new { sessionId = 7, version = stamp.AddSeconds(offset), recipients = new[] { new { userId = 2, trainingRequestId = (int?)null } } })), f.Clock, default);
    await Process("training.scheduled");
    await Process("training.updated", -1);
    await Process("training.unknown");
    attendeeStatus = "cancelled"; await Process("training.updated");
    Check(f.Discord.DirectMessages.Count == 0);
    attendeeStatus = "scheduled"; await Process("training.updated"); await Process("training.updated");
    Check(f.Discord.DirectMessages.Single().Content.Contains("Training updated"));
    scheduled = true; stamp = stamp.AddSeconds(1); await Process("training.scheduled");
    Check(f.Discord.DirectMessages.Last().Content.Contains("Training scheduled"));
    status = attendeeStatus = "cancelled"; stamp = stamp.AddSeconds(1); await Process("training.cancelled");
    Check(f.Discord.DirectMessages.Count == 3 && f.Discord.DirectMessages.Last().Content.Contains("Training cancelled"));
});
Test("training cancellation requires the immutable recipient snapshot", async () => {
    using var f = new Fixture(); await f.Ready();
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    var first = RankedMember("First");
    var second = first with { UserId = 3, DiscordId = "100000000000000004" };
    var stamp = f.Clock.Now;
    DateTimeOffset? cancelledAt = null;
    f.Website.Handler = (_, path, _, _) => path.StartsWith("training-sessions/") ? new {
        id = 7, status = "cancelled", updatedAt = stamp, cancelledAt, training = new { name = "Navigation" },
        attendees = new[] {
            new { userId = 2, status = "cancelled", updatedAt = stamp.AddMinutes(-10), trainingRequestId = (int?)null },
            new { userId = 3, status = "cancelled", updatedAt = stamp, trainingRequestId = (int?)null }
        }
    } : path.StartsWith("discord/members") ? new[] { first, second } : new { dmEnabled = true, trainingCancelled = true };
    var ev = new DomainEvent("30", "training.cancelled", stamp, Wire.Element(new { sessionId = 7, version = stamp }));
    await notifications.Training(ev, f.Clock, default);
    Check(f.Discord.DirectMessages.Count == 0);
    cancelledAt = stamp;
    ev = ev with { Payload = Wire.Element(new { sessionId = 7, version = stamp, recipients = new[] { new { userId = 3, trainingRequestId = (int?)null } } }) };
    await notifications.Training(ev, f.Clock, default);
    Check(f.Discord.DirectMessages.Single().Member == second.DiscordId);
});
Test("pending release suppresses new punishment before reservation", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 9, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", ReleaseRequestedAt = f.Clock.Now.ToString("O"), OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, _, _, _) => mc;
    using var http = new HttpClient(new StaticHttp());
    await new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Punish(new("case:9", "moderation", Wire.Element(new { caseId = 9 })), default);
    Check(f.Discord.Calls.Count == 0 && !f.Website.Requests.Any(r => r.Path.EndsWith("/execution")));
});
Test("reservation replay never dispatches a punishment again", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 9, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, path, _, _) => path.EndsWith("/execution") ? new { token = "recovered-reservation", replay = true } : mc;
    using var http = new HttpClient(new StaticHttp());
    var error = await Throws<ActionFailure>(() => new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Punish(new("case:9", "moderation", Wire.Element(new { caseId = 9 })), default));
    Check(error.Uncertain && f.Discord.Calls.Count == 0);
});
Test("release waits for an uncertain punishment to reconcile across restart", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 9, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    var unresolved = false;
    f.Website.Handler = (method, path, body, _) => {
        var input = Wire.Element(body ?? new { });
        if (path.EndsWith("/execution")) {
            if (input.Text("action") == "reserve") { unresolved = true; mc = mc with { ReleaseRequestedAt = f.Clock.Now.ToString("O"), ExecutionVersion = 2 }; return new { token = "held-reservation", replay = false }; }
            if (input.Text("action") == "release" && unresolved) throw new ApiFailure(409, "conflict", null);
            return new { allowed = true };
        }
        if (method == HttpMethod.Patch && input.Text("status") == "applied") { unresolved = false; mc = mc with { Status = "applied" }; return new { }; }
        return path == "discord/cases/9" ? mc : new { };
    };
    using var http = new HttpClient(new StaticHttp());
    var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    var work = new JournalEntry("case:9", "moderation", Wire.Element(new { caseId = 9 }));
    f.Discord.FailTimeoutAfterEffect = true;
    await Throws<ActionFailure>(() => moderation.Punish(work, default));
    var claim = new DiscordClaimedCommand { Id = 7, ClaimToken = "release-claim", Generation = 1, Payload = Wire.Element(new { caseId = 9 }) };
    var blocked = await Throws<ActionFailure>(() => moderation.Release(claim, default));
    Check(blocked.Retryable && f.Discord.Users[Fixture.Member].TimeoutUntil != null);
    await f.Restart(); moderation = new(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock);
    await moderation.Punish((await f.Store.Read()).Work[work.Id], default);
    await moderation.Release(claim, default);
    Check(f.Discord.Users[Fixture.Member].TimeoutUntil == null && f.Discord.Calls.Count(c => c.StartsWith("timeout:")) == 2);
});
Test("unnamed linked members retain rank sync without importing or clearing nicknames", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { DefaultRoleIds = [], NicknameSync = true, RankRoleSync = true } };
    var linked = RankedMember("Synthetic") with { Username = null };
    f.Website.Handler = (_, path, _, _) => path == "discord/config" ? f.Snapshot : path.StartsWith("discord/members") ? new[] { linked } : path.StartsWith("ranks/discord-roles") ? new[] { new { rankId = 2, discordRoleId = Fixture.Role1 } } : new { };
    await f.Ready();
    await f.Roles.Sync(Fixture.Member, "null-name", default);
    Check(f.Discord.Users[Fixture.Member].Roles.Contains(Fixture.Role1));
    Check(!f.Discord.Calls.Any(c => c.StartsWith("nickname:")));
    await f.Roles.NicknameChanged(Fixture.Member, "Unaccepted name", "null-name-edit", default, linked.NameRevision, linked.UserId);
    Check(!f.Website.Requests.Any(r => r.Method == "PATCH" && r.Path.EndsWith("/name")));
});
Test("training and promotion channel methods use their explicit configured destinations", async () => {
    using var f = new Fixture();
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { TrainingNotificationChannelId = Fixture.Channel, PromotionNotificationChannelId = "100000000000000012" } };
    await f.Ready();
    var linked = RankedMember("Synthetic");
    f.Website.Handler = (_, _, _, _) => new { promotionAnnouncements = true, dmEnabled = false, channelMentionsEnabled = true };
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    await notifications.Promotion("promotion-channel", new("91", "user.rank_changed", f.Clock.Now, Wire.Element(new { changeType = "promotion", userId = linked.UserId, discordUserId = linked.DiscordId, newRankId = 2 })), linked, default);
    Check(f.Discord.Calls.Single(c => c.StartsWith("send:")) == "send:100000000000000012" && f.Discord.DirectMessages.Count == 0);
    Check(f.Discord.Outgoing.Single().MentionUsers.SequenceEqual(new[] { linked.DiscordId }));
    f.Website.Handler = (_, path, _, _) => path.StartsWith("training-sessions/") ? new { id = 7, status = "scheduled", updatedAt = f.Clock.Now, training = new { name = "Navigation" }, attendees = new[] { new { userId = 2, status = "scheduled", trainingRequestId = (int?)null } } }
        : path.StartsWith("discord/members") ? new[] { linked } : new { trainingScheduled = true, dmEnabled = false, channelMentionsEnabled = true };
    await notifications.Training(new("92", "training.scheduled", f.Clock.Now, Wire.Element(new { sessionId = 7, version = f.Clock.Now })), f.Clock, default);
    Check(f.Discord.Calls.Last(c => c.StartsWith("send:")) == "send:" + Fixture.Channel && f.Discord.DirectMessages.Count == 0);
});
Test("cancellation snapshot preserves request opt-outs after attendee links are cleared", async () => {
    using var f = new Fixture(); await f.Ready();
    var subscribed = false; var stamp = f.Clock.Now;
    f.Website.Handler = (_, path, _, _) => path.StartsWith("training-sessions/") ? new { id = 7, status = "cancelled", updatedAt = stamp, training = new { name = "Navigation" }, attendees = Array.Empty<object>() }
        : path.StartsWith("discord/members") ? new[] { RankedMember("Synthetic") }
        : path.StartsWith("training-requests/") ? new { discordEnabled = subscribed } : new { dmEnabled = true, trainingCancelled = true };
    var ev = new DomainEvent("93", "training.cancelled", stamp, Wire.Element(new { sessionId = 7, version = stamp, recipients = new[] { new { userId = 2, trainingRequestId = 5 } } }));
    var notifications = new Notifications(f.Website, f.Discord, f.Store, f.Config);
    await notifications.Training(ev, f.Clock, default); Check(f.Discord.DirectMessages.Count == 0);
    subscribed = true; await notifications.Training(ev, f.Clock, default); await notifications.Training(ev, f.Clock, default);
    Check(f.Discord.DirectMessages.Count == 1 && f.Website.Requests.Any(r => r.Path == "training-requests/5/subscriptions/2"));
});
Test("website and bot share semantic configuration acceptance fixtures", async () => {
    using var f = new Fixture();
    using var fixtures = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "discord-settings-cases.json")));
    using var defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "settings-defaults.json")));
    foreach (var fixture in fixtures.RootElement.EnumerateArray()) {
        var settings = defaults.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        foreach (var patch in fixture.GetProperty("patch").EnumerateObject()) settings[patch.Name] = patch.Value.Clone();
        var policy = Wire.Element(settings).Deserialize<DiscordSettings>(Wire.Json)!;
        var valid = true;
        try { ConfigurationManager.Validate(f.Snapshot with { Settings = policy }); } catch (ActionFailure) { valid = false; }
        Check(valid == fixture.Flag("valid"), fixture.Text("name"));
    }
    await Task.CompletedTask;
});

Test("legacy uncertain work is never upgraded into a new dispatch", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 9, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, _, _, _) => mc;
    using var http = new HttpClient(new StaticHttp());
    var error = await Throws<ActionFailure>(() => new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Punish(new("case:9", "moderation", Wire.Element(new { caseId = 9 }), Phase: "executing"), default));
    Check(error.Uncertain && f.Discord.Calls.Count == 0 && !f.Website.Requests.Any(r => r.Path.EndsWith("/execution")));
});
Test("reviewed punishment retries bind the execution reservation to the live staff command", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 9, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "failed", ExecutionVersion = 2, OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, path, _, _) => path == "discord/cases/9" ? mc : path.EndsWith("/execution") ? new { token = "reviewed-execution", replay = false } : new { };
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, new(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks), new(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    var claim = new DiscordClaimedCommand { Id = 33, Kind = "moderation.retry", Generation = 2, ClaimToken = "review-claim", Payload = Wire.Element(new { caseId = 9 }) };
    await executor.Run(new("command:33", "command", Wire.Element(claim)), default);
    var reservation = f.Website.Requests.Single(r => r.Path.EndsWith("/execution") && r.Body.Text("action") == "reserve").Body;
    Check(reservation.Number("commandId") == 33 && reservation.Number("generation") == 2 && reservation.Text("claimToken") == "review-claim");
    Check((await f.Store.Read()).Work["command:33"].Phase == "done" && f.Discord.Calls.Count(c => c.StartsWith("timeout:")) == 1);
});
Test("legacy localhost journal stays isolated from production and retains pending work", async () => {
    using var f = new Fixture();
    var local = new Uri("http://localhost:3000/api/");
    var remote = new Uri("https://example.test/api/");
    var snapshot = f.Snapshot with { SchemaVersion = 1, Settings = f.Snapshot.Settings with { WebsiteUrl = "http://localhost:3000" } };
    await f.Store.Change(s => s.Configuration = new(snapshot, f.Clock.Now));
    await f.Store.Put(new("keep", "cleanup", Wire.Element(new { caseId = 1 })));
    f.Store.Dispose();
    var file = Path.Combine(f.DirectoryPath, "recovery.json");
    var root = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllBytesAsync(file))!;
    var cached = root["configuration"]!["snapshot"]!;
    var settings = cached["settings"]!.AsObject();
    settings.Remove("trainingNotificationChannelId");
    settings.Remove("promotionNotificationChannelId");
    var legacy = root.ToJsonString();
    await File.WriteAllTextAsync(file, legacy);
    Check(StateStore.SelectDirectory(f.DirectoryPath, local, false) == f.DirectoryPath);
    var error = await Throws<ActionFailure>(() => Task.FromResult(StateStore.SelectDirectory(f.DirectoryPath, remote, false)));
    Check(error.Code == "use_production_state");
    var production = StateStore.SelectDirectory(f.DirectoryPath, remote, true);
    Check(!Directory.Exists(production));
    using (var isolated = new StateStore(production)) {
        Check((await isolated.Read()).Work.Count == 0);
        await isolated.Put(new("production", "report", Wire.Element(new { })));
    }
    using (var reopened = new StateStore(StateStore.SelectDirectory(f.DirectoryPath, remote, true)))
        Check((await reopened.Read()).Work.Keys.Single() == "production");
    await f.Restart();
    Check(f.Config.Current == null && (await f.Store.Read()).Work.Keys.Single() == "keep");
    Check(await File.ReadAllTextAsync(file) == legacy);
    f.Snapshot = f.Snapshot with { Settings = f.Snapshot.Settings with { GuildId = "100000000000000029" } };
    Check((await Throws<ActionFailure>(() => f.Config.Verify(default))).Code == "guild_changed");
    f.Store.Dispose();
    cached["schemaVersion"] = 2;
    await File.WriteAllTextAsync(file, root.ToJsonString());
    await Throws<InvalidDataException>(() => Task.FromResult(new StateStore(f.DirectoryPath)));
    await File.WriteAllTextAsync(file, legacy);
    using var unlocked = new StateStore(f.DirectoryPath);
});
Test("protocol upgrade preserves recovery work but requires a fresh configuration", async () => {
    using var f = new Fixture(); await f.Ready();
    await f.Store.Put(new("preserved-work", "report", Wire.Element(new { eventId = "preserved-work" })));
    await f.Store.Change(state => state.Configuration = new(f.Snapshot with { SchemaVersion = 1 }, f.Clock.Now));
    await f.Restart();
    Check(f.Config.Current == null && (await f.Store.Read()).Work.ContainsKey("preserved-work"));
    await f.Config.Verify(default); Check(f.Config.Current!.SchemaVersion == 2);
});
Test("legacy uncertain journals block startup before any release worker can run", async () => {
    using var f = new Fixture(); await f.Ready();
    await f.Store.Put(new("legacy-case", "moderation", Wire.Element(new { caseId = 9 }), Phase: "uncertain"));
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    var moderation = new Moderation(f.Website, f.Discord, f.Store, f.Config, media, f.Locks, f.Clock);
    var announcements = new Announcements(f.Website, f.Discord, f.Store, f.Config, f.Effects, media, f.Locks);
    var executor = new CommandExecutor(f.Website, f.Store, f.Config, f.Roles, announcements, moderation, new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    var runtime = new BotRuntime(f.Website, f.Discord, f.Store, f.Config, f.Roles, moderation, announcements, executor, new(f.Website, f.Store), new(f.Discord, f.Store, Fixture.Member, f.Clock), new(f.Website, f.Discord, f.Store, f.Config), f.Clock);
    f.Website.Requests.Clear();
    var error = await Throws<ActionFailure>(() => runtime.Run(default));
    Check(error.Code == "legacy_execution_unresolved" && f.Website.Requests.Count == 0 && f.Discord.Calls.Count == 0);
});
Test("a recovered undispatched reservation rechecks current policy before execution", async () => {
    using var f = new Fixture(); await f.Ready();
    var mc = new DiscordCase { Id = 9, MemberId = Fixture.Member, GuildId = Fixture.Guild, Action = "timeout", Status = "pending", OccurredAt = f.Clock.Now.ToString("O"), ConfigSnapshot = f.Snapshot.Settings };
    f.Website.Handler = (_, path, _, _) => path == "discord/cases/9" ? mc : path.EndsWith("/execution") ? new { token = "fresh-reservation", replay = false } : new { };
    using var http = new HttpClient(new StaticHttp());
    await new Moderation(f.Website, f.Discord, f.Store, f.Config, new(http), f.Locks, f.Clock).Punish(new("case:9", "moderation", Wire.Element(new { caseId = 9 }), Phase: "reserved", Result: Wire.Element(new { executionToken = "old-reservation" })), default);
    var calls = f.Website.Requests.Where(r => r.Path.EndsWith("/execution")).ToArray();
    Check(calls.Length == 2 && calls[0].Body.Text("action") == "settle" && calls[0].Body.Text("token") == "old-reservation" && calls[1].Body.Text("action") == "reserve");
    Check(f.Discord.Calls.Count(c => c.StartsWith("timeout:")) == 1);
});
Test("local image previews allow explicit loopback HTTP without weakening attachment origins", async () => {
    using var http = new HttpClient(new StaticHttp()); var media = new MediaDownloader(http);
    Check((await media.Image("http://127.0.0.1:3000/orbats/1/opengraph-image", "http://127.0.0.1:3000", default)).Length == 3);
    await Throws<ActionFailure>(() => media.Image("http://website.invalid/image", "http://website.invalid", default));
    await Throws<ActionFailure>(() => media.Image("http://127.0.0.1:3000/image", "https://website.invalid", default));
    await Throws<ActionFailure>(() => media.Attachment(new("test.png", "image/png", "http://127.0.0.1:3000/image", 3), 100, default));
});
Test("preview interaction namespaces preserve button and selector visuals and isolate normal handlers", () => {
    var scope = new InteractionScope("visual:test-run:");
    var original = new Discord.ComponentBuilder().WithButton("Cancel", "cancel:10", Discord.ButtonStyle.Danger).WithButton("Open", style: Discord.ButtonStyle.Link, url: "https://website.invalid/orbats/10")
        .WithSelectMenu(new Discord.SelectMenuBuilder().WithCustomId("squad:10").WithPlaceholder("Choose a squad").AddOption("Alpha", "1"), 1).Build();
    var scoped = scope.Encode(original);
    var rows = scoped.Components.OfType<Discord.ActionRowComponent>().ToArray();
    var cancel = (Discord.ButtonComponent)rows[0].Components.First();
    Check(cancel.Label == "Cancel" && cancel.Style == Discord.ButtonStyle.Danger && scope.Decode(cancel.CustomId) == "cancel:10");
    var link = (Discord.ButtonComponent)rows[0].Components.Last(); Check(link.CustomId == null && link.Url == "https://website.invalid/orbats/10");
    var selector = (Discord.SelectMenuComponent)rows[1].Components.Single(); Check(scope.Decode(selector.CustomId) == "squad:10" && selector.Options.Single().Value == "1");
    Check(scope.Decode("cancel:10") == null && scope.Encode(cancel.CustomId) == cancel.CustomId);
    Check(!int.TryParse(cancel.CustomId.Split(':')[1], out _));
    return Task.CompletedTask;
});
int failures = 0;
foreach (var test in tests) { try { await test.Run(); Console.WriteLine("PASS " + test.Name); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + test.Name + ": " + e.GetType().Name + " " + e.Message); } }
File.WriteAllText(Path.Combine(Path.GetTempPath(), "sixmd-contract-requests.json"), JsonSerializer.Serialize(FakeWebsite.ContractRequests, Wire.Json));
Console.WriteLine($"{tests.Count - failures}/{tests.Count} passed (fake adapters; no live Discord calls)");
return failures == 0 ? 0 : 1;

internal sealed class StaticHttp(Func<HttpRequestMessage, HttpResponseMessage>? handler = null) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(handler?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }); }
}

internal sealed class FakeThreadSource(Func<ThreadParent, ThreadList, InventoryItem[]> items) : IThreadSource
{
    public List<(string Parent, ThreadList List)> Calls { get; } = [];
    public async IAsyncEnumerable<InventoryItem> List(ThreadParent parent, ThreadList list, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        Calls.Add((parent.Id, list)); await Task.CompletedTask;
        foreach (var item in items(parent, list)) { ct.ThrowIfCancellationRequested(); yield return item; }
    }
}
