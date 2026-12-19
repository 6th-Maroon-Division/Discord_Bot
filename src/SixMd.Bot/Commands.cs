using System.Text.Json;
namespace SixMd.Bot;
public sealed class CommandExecutor(IWebsite website, StateStore store, ConfigurationManager config, RolesAndNames roles, Announcements announcements, Moderation moderation, BulkActions bulk, TimeProvider clock)
{
    public async Task Claim(CancellationToken ct)
    {
        config.RequireFresh();
        await bulk.RecoverReceipts(clock.GetUtcNow(), ct);
        var claim = await website.Post<DiscordClaimedCommand?>("discord/commands/claim", new { }, ct);
        if (claim == null) return;
        var key = "command:" + claim.Id;
        var state = await store.Read(ct);
        var prior = state.Work.GetValueOrDefault(key);
        await store.Put(new(key, "command", Wire.Element(claim), prior != null && prior.Payload.Number("generation") == claim.Generation ? prior.Phase : "pending", prior?.Attempts ?? 0, prior?.Due, prior?.Result), ct);
    }
    public async Task Run(JournalEntry work, CancellationToken ct)
    {
        config.RequireFresh(); if (work.Due > clock.GetUtcNow()) return;
        var claim = work.Payload.Deserialize<DiscordClaimedCommand>(Wire.Json)!;
        if (work.Phase == "acknowledge") {
            // Terminal website receipts can be replayed after lease expiry. Never redo their Discord effects.
            await Complete(claim, work.Result!.Value, ct); await store.Put(work with { Phase = work.Result.Value.Flag("success") ? "done" : "failed" }, ct); return;
        }
        // Validate the durable claim before effects, including after process restart. A refused lease fences execution.
        try { await website.Post<JsonElement>($"discord/commands/{claim.Id}/lease", new { claimToken = claim.ClaimToken, generation = claim.Generation }, ct); }
        catch (ApiFailure e) when (e.Status is 409 or 403) { await store.Put(work with { Phase = "superseded" }, ct); return; }
        await using var lease = new LeaseScope(website, claim, ct); ct = lease.Token;
        var attempt = work.Attempts + 1;
        try {
            Dictionary<string, string> result = new();
            switch (claim.Kind) {
                case "menu.publish": result = await announcements.PublishMenu(claim, ct); break;
                case "announcement.publish": case "announcement.refresh": case "announcement.reping": case "announcement.repost": result = await announcements.Command(claim, ct); break;
                case "timeout.release": await moderation.Release(claim, ct); break;
                case "moderation.retry":
                    var retryKey = "reviewed-case:" + claim.Id;
                    var retryWork = (await store.Read(ct)).Work.GetValueOrDefault(retryKey) ?? new JournalEntry(retryKey, "reviewed.moderation", Wire.Element(new { caseId = claim.Payload.Number("caseId") }));
                    await moderation.Punish(retryWork, ct, claim); break;
                case "cleanup.retry":
                    var cleanupCase = await website.Get<DiscordCase>($"discord/cases/{claim.Payload.Number("caseId")}", ct);
                    if (!await moderation.Cleanup(cleanupCase, ct)) throw new ActionFailure("cleanup_incomplete", true);
                    break;
                case "bulk.preview": case "bulk.execute": await bulk.Run(claim, ct); break;
                case "join.retry":
                    if (claim.Payload.Number("configRevision") != config.Current!.Revision) throw new ActionFailure("configuration_changed");
                    var joinKey = "staff-join:" + claim.Id; var saved = (await store.Read(ct)).Work.GetValueOrDefault(joinKey) ?? new JournalEntry(joinKey, "staff.join", Wire.Element(new { member = claim.Payload.Text("memberId"), eventId = joinKey }));
                    // Three configured attempts while maintaining this website claim, with ban/freshness checks on each attempt.
                    while (saved.Phase is not "done" and not "failed") {
                        if (saved.Due > clock.GetUtcNow()) await WaitWithFreshness(saved.Due.Value - clock.GetUtcNow(), ct);
                        if (config.Current!.Revision != claim.Payload.Number("configRevision")) throw new ActionFailure("configuration_changed");
                        await roles.AssignJoin(saved, ct); saved = (await store.Read(ct)).Work[joinKey];
                    }
                    if (saved.Phase == "failed") throw new ActionFailure("join_roles_failed"); break;
                case "sync.all":
                    foreach (var member in await website.All<DiscordMember>("discord/members", ct)) { config.RequireFresh(); await roles.Sync(member.DiscordId, "command:" + claim.Id + ":" + member.DiscordId, ct); } break;
                case "welcome.test":
                    var welcome = new JournalEntry("welcome-test:" + claim.Id, "welcome", Wire.Element(new { member = TestMemberIdProvider(), eventId = "test" }));
                    await roles.Welcome(welcome, ct, preview: true); break;
                default: throw new ActionFailure("unsupported_command");
            }
            ct.ThrowIfCancellationRequested();
            if (claim.Kind == "bulk.preview") { await store.Put(work with { Phase = "done" }, ct); return; }
            if (claim.Kind is "announcement.publish" or "announcement.reping") {
                var notificationKey = "personal-orbat:" + claim.Id;
                await store.Change(s => { if (!s.Work.ContainsKey(notificationKey)) s.Work[notificationKey] = new(notificationKey, "notify.orbat", Wire.Element(new { commandId = claim.Id, orbatId = claim.Payload.Number("orbatId"), channelId = claim.Payload.Text("channelId") })); }, ct);
            }
            var receipt = Wire.Element(new { success = true, result });
            await store.Put(work with { Phase = "acknowledge", Result = receipt, Attempts = attempt }, ct);
            await Complete(claim, receipt, ct); await store.Put(work with { Phase = "done", Result = receipt, Attempts = attempt }, ct);
        } catch (Exception e) when (e is ActionFailure or ApiFailure) {
            var uncertain = e is ActionFailure { Uncertain: true };
            var retryable = e is ActionFailure { Retryable: true } || e is ApiFailure { Retryable: true };
            var state = await store.Read(CancellationToken.None);
            if (state.Work.TryGetValue(work.Id, out var current) && current.Phase == "acknowledge") return; // lost receipt response: replay exact receipt
            if (e is ApiFailure { Status: 401 or 403 }) throw;
            if (retryable && !uncertain && attempt < 6) {
                var wait = e is ActionFailure af ? af.Wait : ((ApiFailure)e).RetryAfter;
                await store.Put(work with { Attempts = attempt, Due = clock.GetUtcNow() + RetryPolicy.Delay(config.Current!.Settings, attempt - 1, wait, Random.Shared.NextDouble()) }, CancellationToken.None); return;
            }
            var failure = Wire.Element(new { success = false, result = new { }, errorCode = e is ActionFailure action ? action.Code : ((ApiFailure)e).Code });
            await store.Put(work with { Phase = "acknowledge", Result = failure, Attempts = attempt }, CancellationToken.None);
            await Complete(claim, failure, ct);
            await store.Put(work with { Phase = "failed", Result = failure, Attempts = attempt }, CancellationToken.None);
        }
    }
    public async Task MaintainLeases(CancellationToken ct)
    {
        foreach (var work in (await store.Read(ct)).Work.Values.Where(w => w.Kind == "command" && w.Phase == "pending" && w.Due != null)) {
            var claim = work.Payload.Deserialize<DiscordClaimedCommand>(Wire.Json)!;
            try { await website.Post<JsonElement>($"discord/commands/{claim.Id}/lease", new { claimToken = claim.ClaimToken, generation = claim.Generation }, ct); }
            catch (ApiFailure e) when (e.Status is 403 or 409) { await store.Put(work with { Phase = "superseded" }, ct); }
        }
    }
    public Func<string> TestMemberIdProvider { get; init; } = () => throw new ActionFailure("discord_identity_unavailable");
    private async Task WaitWithFreshness(TimeSpan delay, CancellationToken ct)
    {
        var until = clock.GetUtcNow() + delay;
        while (clock.GetUtcNow() < until) { config.RequireFresh(); var remaining = until - clock.GetUtcNow(); await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), ct); }
    }
    private Task<JsonElement> Complete(DiscordClaimedCommand claim, JsonElement receipt, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["claimToken"] = claim.ClaimToken, ["generation"] = claim.Generation, ["success"] = receipt.Flag("success"), ["result"] = receipt.GetProperty("result") };
        if (!receipt.Flag("success")) body["errorCode"] = receipt.Text("errorCode");
        return website.Post<JsonElement>($"discord/commands/{claim.Id}/complete", body, ct);
    }
}
