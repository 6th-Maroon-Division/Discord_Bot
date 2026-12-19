using System.Text.Json;
namespace SixMd.Bot;
public sealed class MediaDownloader(HttpClient http)
{
    public async Task<byte[]> Download(string url, long maximum, Func<Uri, bool> allowed, CancellationToken ct, bool allowLoopbackHttp = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(allowLoopbackHttp && uri.Scheme == "http" && uri.IsLoopback)) || !allowed(uri) || uri.UserInfo.Length > 0) throw new ActionFailure("media_origin_invalid");
        try {
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new ActionFailure("media_inaccessible", (int)response.StatusCode >= 500);
        if (response.Content.Headers.ContentLength > maximum) throw new ActionFailure("capture_oversized");
        await using var source = await response.Content.ReadAsStreamAsync(ct); using var target = new MemoryStream(); var buffer = new byte[65536];
        while (true) { var count = await source.ReadAsync(buffer, ct); if (count == 0) break; if (target.Length + count > maximum) throw new ActionFailure("capture_oversized"); await target.WriteAsync(buffer.AsMemory(0, count), ct); }
        return target.ToArray();
        } catch (HttpRequestException) { throw new ActionFailure("media_inaccessible", true); }
        catch (IOException) { throw new ActionFailure("media_inaccessible", true); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ActionFailure("media_timeout", true); }
    }
    public Task<byte[]> Attachment(AttachmentData file, long remaining, CancellationToken ct) => Download(file.Url, remaining, u => u.Host is "cdn.discordapp.com" or "media.discordapp.net", ct);
    public Task<byte[]> Image(string url, string websiteUrl, CancellationToken ct)
    {
        var origin = new Uri(websiteUrl);
        return Download(url, 8 * 1024 * 1024, u => u.Host == origin.Host && u.Port == origin.Port && u.Scheme == origin.Scheme, ct, allowLoopbackHttp: origin.IsLoopback && origin.Scheme == "http");
    }
}
public sealed class Moderation(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config, MediaDownloader media, KeyedLocks locks, TimeProvider clock)
{
    public static OutgoingMessage LogMessage(int caseId, DiscordSettings settings) =>
        MessageCard.From(settings).Post($"**Moderation case #{caseId}**\n[Review case]({settings.WebsiteUrl.TrimEnd('/')}/admin/discord)", "case-log:" + caseId);
    public async Task Reconcile(CancellationToken ct)
    {
        var cases = await website.All<DiscordCase>("discord/cases", ct);
        var guild = config.Current!.Settings.GuildId;
        await store.Change(s => {
            foreach (var mc in cases.Where(c => c.GuildId == guild && c.Action != "exempt")) {
                if (mc.Action == "ban") s.BannedMembers.Add(mc.MemberId);
                var caseKey = "case:" + mc.Id;
                if (mc.Status == "pending" && !s.Work.ContainsKey(caseKey)) s.Work[caseKey] = new(caseKey, "moderation", Wire.Element(new { caseId = mc.Id }));
                var cleanupKey = "cleanup:" + mc.Id;
                if ((mc.Cleanup == null || mc.Cleanup.Value.Number("failed") > 0) && !s.Work.ContainsKey(cleanupKey)) s.Work[cleanupKey] = new(cleanupKey, "cleanup", Wire.Element(new { caseId = mc.Id }));
            }
        }, ct);
    }
    public async Task Trigger(MessageState message, CancellationToken ct)
    {
        config.RequireFresh(); var c = config.Current!;
        if (!c.Settings.HoneypotEnabled || message.ChannelId != c.Settings.HoneypotChannelId) return;
        var member = await discord.Member(c.Settings.GuildId, message.AuthorId, ct); if (member == null) return;
        var moderationCase = await website.Post<DiscordCase>("discord/cases", new { triggerId = message.Id, guildId = c.Settings.GuildId, memberId = message.AuthorId, roleIds = member.Roles, configRevision = c.Revision, occurredAt = message.SentAt }, ct);
        if (moderationCase.Action == "exempt") return;
        if (moderationCase.Action == "ban") { await store.Change(s => s.BannedMembers.Add(message.AuthorId), ct); locks.CancelMember(message.AuthorId); }
        await store.Change(s => { var key = "case:" + moderationCase.Id; if (!s.Work.ContainsKey(key)) s.Work[key] = new(key, "moderation", Wire.Element(new { caseId = moderationCase.Id }));
            var cleanupKey = "cleanup:" + moderationCase.Id;
            if (!s.Work.ContainsKey(cleanupKey)) s.Work[cleanupKey] = new(cleanupKey, "cleanup", Wire.Element(new { caseId = moderationCase.Id })); }, ct);
    }
    public async Task Punish(JournalEntry work, CancellationToken ct, DiscordClaimedCommand? reviewed = null)
    {
        config.RequireFresh();
        var caseId = work.Payload.Number("caseId"); var mc = await website.Get<DiscordCase>($"discord/cases/{caseId}", ct);
        using var held = await locks.Acquire("member:" + mc.MemberId, ct);
        if (mc.Action == "ban") await store.Change(s => s.BannedMembers.Add(mc.MemberId), ct);
        var state = await store.Read(ct);
        if (mc.ReleasedAt != null || mc.Status == "released" || state.ReleasedCases.Contains(caseId)) { await Cleanup(mc, ct); await store.Put(work with { Phase = "done" }, ct); return; }
        if (mc.Status == "failed" && reviewed == null && string.IsNullOrEmpty(work.Result?.Text("executionToken"))) { await store.Put(work with { Phase = "failed" }, ct); return; }
        if (mc.Status != "applied") {
            var token = work.Result?.Text("executionToken") ?? "";
            if (work.Phase == "reserved" && token.Length > 0) {
                // The journal proves dispatch never started. Retire this old authorization
                // and recheck current policy/roles rather than using it after a restart.
                await website.Post<JsonElement>($"discord/cases/{caseId}/execution", new { action = "settle", token }, ct);
                work = work with { Phase = "pending", Result = null, Attempts = work.Attempts + 1 };
                await store.Put(work, ct); token = "";
            }
            if (mc.ReleaseRequestedAt != null && work.Phase is not "executing" and not "uncertain") {
                if (token.Length > 0) await website.Post<JsonElement>($"discord/cases/{caseId}/execution", new { action = "settle", token }, ct);
                await store.Put(work with { Phase = "done" }, ct); return;
            }
            var member = await discord.Member(mc.GuildId, mc.MemberId, ct);
            if (token.Length == 0 && work.Phase is "executing" or "uncertain") throw new ActionFailure("legacy_execution_unresolved", uncertain: true);
            if (token.Length == 0) {
                JsonElement reservation;
                try { reservation = await website.Post<JsonElement>($"discord/cases/{caseId}/execution", new { action = "reserve", requestKey = work.Id + ":" + work.Attempts,
                    version = mc.ExecutionVersion, configRevision = config.Current!.Revision, roleIds = member?.Roles ?? [], commandId = reviewed?.Id, claimToken = reviewed?.ClaimToken, generation = reviewed?.Generation }, ct); }
                catch (ApiFailure e) when (e.Status == 409) { throw new ActionFailure("punishment_not_authorized"); }
                token = reservation.Text("token");
                if (token.Length == 0 || reservation.Flag("replay")) throw new ActionFailure("execution_reconciliation_required", uncertain: true);
                work = work with { Phase = "reserved", Result = Wire.Element(new { executionToken = token }) };
                await store.Put(work, ct);
            }
            try {
                if (mc.Action == "ban") {
                    var banned = await discord.IsBanned(mc.GuildId, mc.MemberId, ct);
                    if (!banned && (work.Phase is "executing" or "uncertain")) throw new ActionFailure("uncertain_ban", uncertain: true);
                    if (!banned) { work = work with { Phase = "executing", Attempts = work.Attempts + 1 }; await store.Put(work, ct); await discord.Ban(mc.GuildId, mc.MemberId, ct); }
                    await website.Patch<JsonElement>($"discord/cases/{caseId}", new { status = "applied", executionToken = token }, ct);
                } else {
                    var persisted = work.Result;
                    var appliedAt = persisted is { } result && result.Text("appliedAt").Length > 0 ? DateTimeOffset.Parse(result.Text("appliedAt")) : clock.GetUtcNow();
                    var until = persisted is { } saved && saved.Text("timeoutUntil").Length > 0 ? DateTimeOffset.Parse(saved.Text("timeoutUntil")) : appliedAt.AddHours(Math.Max(24, mc.ConfigSnapshot.TimeoutHours));
                    if (work.Phase is "executing" or "uncertain") {
                        if (member?.TimeoutUntil is not { } actual || actual < until.AddSeconds(-1)) throw new ActionFailure("uncertain_timeout", uncertain: true);
                    } else {
                        var dispatch = await discord.ApplyTimeout(mc.GuildId, mc.MemberId, TimeSpan.FromHours(Math.Max(24, mc.ConfigSnapshot.TimeoutHours)), async planned => {
                            work = work with { Phase = "executing", Result = Wire.Element(new { executionToken = token, appliedAt = planned.AppliedAt, timeoutUntil = planned.TimeoutUntil }), Attempts = work.Attempts + 1 };
                            await store.Put(work, ct);
                        }, ct);
                        appliedAt = dispatch.AppliedAt; until = dispatch.TimeoutUntil;
                    }
                    await website.Patch<JsonElement>($"discord/cases/{caseId}", new { status = "applied", executionToken = token, appliedAt, timeoutUntil = until }, ct);
                }
            } catch (ActionFailure failure) when (!failure.Uncertain) {
                // Only a definite rejection can release a reservation for a later attempt.
                await website.Post<JsonElement>($"discord/cases/{caseId}/execution", new { action = "settle", token }, ct);
                await store.Put(work with { Phase = "pending", Result = null }, ct);
                throw;
            }
        }
        await Cleanup(mc, ct); await store.Put(work with { Phase = "done" }, ct);
        var s = config.Current!.Settings;
        if (s.StaffLogChannelId.Length > 0) await discord.Send(s.StaffLogChannelId, LogMessage(caseId, s), ct);
    }
    public async Task ReportFailure(JournalEntry work, CancellationToken ct)
    {
        var id = work.Payload.Number("caseId");
        var current = await website.Get<DiscordCase>($"discord/cases/{id}", ct);
        if (current.Status == "pending" && current.ReleasedAt == null && current.ReleaseRequestedAt == null && current.Action != "exempt") await website.Patch<JsonElement>($"discord/cases/{id}", new { status = "failed" }, ct);
    }
    public async Task UploadPending(JournalEntry entry, CancellationToken ct)
    {
        if (entry.Phase != "pending") return;
        await website.Post<JsonElement>("discord/evidence", entry.Payload, ct);
        await store.Put(entry with { Payload = Wire.Element(new { messageId = entry.Payload.Text("messageId"), channelId = entry.Payload.Text("channelId"), fingerprint = entry.Result?.Text("fingerprint") ?? "" }), Phase = "uploaded" }, ct);
        var caseId = entry.Payload.Number("caseId");
        var key = "cleanup:" + caseId;
        await store.Change(s => { if (!s.Work.ContainsKey(key)) s.Work[key] = new(key, "cleanup", Wire.Element(new { caseId })); }, ct);
    }
    private static string Fingerprint(MessageState message) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { message.Content, attachments = message.Attachments.Select(a => new { a.Name, a.ContentType, a.Size }) }, Wire.Json)));
    public async Task<bool> Cleanup(DiscordCase mc, CancellationToken ct)
    {
        var triggerAt = DateTimeOffset.Parse(mc.OccurredAt); var since = triggerAt.AddMinutes(-30);
        var coverage = await discord.DiscoverHistory(mc.GuildId, ct);
        var channels = coverage.Channels.DistinctBy(c => c.Id);
        var outcomes = new List<object>(); int scanned = 0, deleted = 0, failed = coverage.Issues.Length, evidenceFailed = 0;
        foreach (var channel in channels) {
            try {
                await foreach (var message in discord.History(channel.Id, since, ct)) {
                    if (message.AuthorId != mc.MemberId || message.SentAt > triggerAt) continue;
                    scanned++; var key = $"evidence:{mc.Id}:{message.Id}";
                    var state = await store.Read(ct);
                    if (state.Work.TryGetValue(key, out var completed) && completed.Phase == "deleted") { deleted++; continue; }
                    try {
                        if (!state.Work.TryGetValue(key, out var prior) || prior.Phase != "uploaded") {
                            if (prior == null) {
                            if (message.Attachments.Length > 10 || message.Content.Length > 20000 || message.Attachments.Sum(a => a.Size) > 8 * 1024 * 1024) throw new ActionFailure("capture_oversized");
                            var files = new List<object>(); long total = 0;
                            foreach (var file in message.Attachments) { var bytes = await media.Attachment(file, 8 * 1024 * 1024 - total, ct); total += bytes.Length; files.Add(new { name = file.Name, contentType = file.ContentType, dataBase64 = Convert.ToBase64String(bytes) }); }
                            prior = new(key, "evidence", Wire.Element(new { caseId = mc.Id, messageId = message.Id, channelId = message.ChannelId, authorId = message.AuthorId, sentAt = message.SentAt, content = message.Content, attachments = files }), Result: Wire.Element(new { fingerprint = Fingerprint(message) }));
                            }
                            var payload = prior.Payload;
                            if (JsonSerializer.SerializeToUtf8Bytes(payload).Length > 12_000_000) throw new ActionFailure("capture_oversized");
                            await store.Put(prior, ct);
                            await website.Post<JsonElement>("discord/evidence", payload, ct);
                            // Remove acknowledged local content/bytes. Website owns retention/recovery.
                            await store.Put(new(key, "evidence", Wire.Element(new { messageId = message.Id, channelId = message.ChannelId, fingerprint = prior.Result?.Text("fingerprint") ?? Fingerprint(message) }), "uploaded"), ct);
                        }
                        var current = await discord.Message(message.ChannelId, message.Id, ct);
                        var capture = (await store.Read(ct)).Work[key];
                        if (current != null && capture.Payload.Text("fingerprint") != Fingerprint(current)) throw new ActionFailure("capture_changed");
                        if (current == null) throw new ActionFailure("message_inaccessible");
                        await discord.Delete(message.ChannelId, message.Id, ct);
                        await store.Put(new(key, "evidence", Wire.Element(new { messageId = message.Id, channelId = message.ChannelId }), "deleted"), ct);
                        deleted++; if (outcomes.Count < 500) outcomes.Add(new { messageId = message.Id, status = "deleted" });
                    } catch (Exception e) when (e is ActionFailure or ApiFailure) { failed++; if ((await store.Read(ct)).Work.GetValueOrDefault(key)?.Phase != "uploaded") evidenceFailed++; if (outcomes.Count < 500) outcomes.Add(new { messageId = message.Id, status = "failed", errorCode = e is ActionFailure af ? af.Code : "evidence_upload_failed" }); }
                }
            } catch (Exception e) when (e is ActionFailure or ApiFailure or Discord.Net.HttpException) { failed++; }
        }
        await website.Patch<JsonElement>($"discord/cases/{mc.Id}", new { cleanup = new { scanned, deleted, failed, evidenceFailed, messages = outcomes } }, ct);
        if (failed > 0) {
            var retryId = "cleanup:" + mc.Id;
            if (!(await store.Read(ct)).Work.ContainsKey(retryId)) await store.Put(new(retryId, "cleanup", Wire.Element(new { caseId = mc.Id })), ct);
        }
        return failed == 0;
    }
    public async Task RetryCleanup(JournalEntry work, CancellationToken ct)
    {
        var mc = await website.Get<DiscordCase>($"discord/cases/{work.Payload.Number("caseId")}", ct);
        if (await Cleanup(mc, ct)) { await store.Put(work with { Phase = "done" }, ct); return; }
        var attempts = work.Attempts + 1;
        await store.Put(work with { Attempts = attempts, Phase = attempts >= 6 ? "failed" : "pending", Due = clock.GetUtcNow() + RetryPolicy.Delay(config.Current!.Settings, attempts - 1, null, Random.Shared.NextDouble()) }, ct);
    }
    public async Task Release(DiscordClaimedCommand command, CancellationToken ct)
    {
        config.RequireFresh(); var caseId = command.Payload.Number("caseId");
        var mc = await website.Get<DiscordCase>($"discord/cases/{caseId}", ct);
        using var held = await locks.Acquire("member:" + mc.MemberId, ct);
        try { await website.Post<JsonElement>($"discord/cases/{caseId}/execution", new { action = "release", commandId = command.Id, claimToken = command.ClaimToken, generation = command.Generation }, ct); }
        catch (ApiFailure e) when (e.Status == 409) { throw new ActionFailure("punishment_unresolved", true); }
        await store.Change(s => s.ReleasedCases.Add(caseId), ct); // persistent fence before clearing Discord timeout
        var member = await discord.Member(mc.GuildId, mc.MemberId, ct);
        if (member?.TimeoutUntil != null) await discord.Timeout(mc.GuildId, mc.MemberId, null, ct);
    }
}
