using System.Text.Json;
namespace SixMd.Bot;
public sealed class BotRuntime(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config, RolesAndNames roles, Moderation moderation, Announcements announcements, CommandExecutor commands, EventPoller events, OutageAlerts alerts, Notifications notifications, TimeProvider clock)
{
    private volatile bool apiAvailable;
    private DateTimeOffset nextVerify, nextHeartbeat, nextReconcile, nextLease;
    public async Task Queue(string kind, object payload, string? stableId = null, CancellationToken ct = default)
    {
        var key = stableId ?? "gateway:" + Guid.NewGuid().ToString("N");
        await store.Change(s => { if (!s.Work.ContainsKey(key)) {
            var body = Wire.Element(payload);
            if (kind == "gateway.nickname") {
                var member = body.Text("member");
                var nickname = body.TryGetProperty("nickname", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var guild = body.Text("guild");
                // A bot update can arrive while a genuine manual edit is waiting to run.
                if (nickname != null && nickname == s.NicknameEchoes.GetValueOrDefault(member)) return;
                // Only the most recent unprocessed edit for this guild member is relevant.
                var older = s.Work.Values.Where(w => w.Kind == kind && w.Phase == "pending" &&
                    w.Payload.Text("member") == member && w.Payload.Text("guild") == guild).ToArray();
                foreach (var edit in older) s.Work[edit.Id] = edit with { Phase = "superseded" };
                body = Wire.Element(new {
                    member, guild, nickname,
                    observedUserId = s.LinkedUserIds.GetValueOrDefault(member, -1),
                    observedRevision = s.NameRevisions.GetValueOrDefault(member, -1)
                });
            }
            s.Work[key] = new(key, kind, body);
        } }, ct);
    }
    public async Task Run(CancellationToken ct)
    {
        await config.LoadCache(ct);
        // Pre-protocol in-flight writes have no server reservation. Do not start any
        // worker (especially release) until the operator has reconciled that history.
        if ((await store.Read(ct)).Work.Values.Any(w => (w.Kind is "moderation" or "reviewed.moderation")
            && (w.Phase is "executing" or "uncertain") && string.IsNullOrEmpty(w.Result?.Text("executionToken"))))
            throw new ActionFailure("legacy_execution_unresolved");
        await Task.WhenAll(ConfigurationLoop(ct), WorkLoop(ct));
    }
    private async Task ConfigurationLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested) {
            try {
                if (discord.Connected && clock.GetUtcNow() >= nextVerify) {
                    try {
                        await config.Verify(ct);
                        // Read protocol indexes before enabling work: missing deployment endpoints leave the executor paused.
                        await website.Get<JsonElement>("discord/announcements?limit=1", ct);
                        await website.Get<JsonElement>("discord/menu-messages?limit=1", ct);
                        foreach (var aggregate in EventPoller.Aggregates) await website.Get<JsonElement>($"events?aggregate={aggregate}&cursor=0&limit=1", ct);
                        await store.Change(s => s.DeploymentVerified = true, ct);
                        apiAvailable = true;
                        nextVerify = clock.GetUtcNow().AddSeconds(config.Current!.Settings.PollSeconds);
                        await alerts.Update(true, false, ct);
                    } catch (Exception e) when (e is ApiFailure or ActionFailure) { apiAvailable = false; nextVerify = clock.GetUtcNow().AddSeconds(config.Current?.Settings.PollSeconds ?? 60); if (e is ApiFailure { RetryAfter: { } wait } && clock.GetUtcNow() + wait > nextVerify) nextVerify = clock.GetUtcNow() + wait; Log(e); }
                }
                if (apiAvailable && clock.GetUtcNow() >= nextLease) { await commands.MaintainLeases(ct); nextLease = clock.GetUtcNow().AddSeconds(45); }
                if (!apiAvailable) await alerts.Update(false, !config.Fresh, ct);
                if (discord.Connected && config.Current != null && clock.GetUtcNow() >= nextHeartbeat) {
                    nextHeartbeat = clock.GetUtcNow().AddSeconds(config.Current.Settings.HeartbeatSeconds);
                    try { await config.Heartbeat(ct); } catch (Exception e) when (e is ApiFailure or ActionFailure) { Log(e, "heartbeat"); }
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is ApiFailure or ActionFailure) { apiAvailable = false; Log(e); }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }
    private async Task WorkLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested) {
            try {
                if (discord.Connected && config.Fresh && (await store.Read(ct)).DeploymentVerified) {
                    if (apiAvailable) {
                        foreach (var aggregate in EventPoller.Aggregates) await events.Poll(aggregate, ct);
                        await commands.Claim(ct);
                    }
                    var state = await store.Read(ct);
                    // Release commands go before delayed punishments. Welcome work runs before join assignment.
                    var work = state.Work.Values.Where(w => (w.Phase is "pending" or "reserved" or "executing" or "acknowledge" || w.Phase == "uncertain" && (w.Kind is "moderation" or "reviewed.moderation")) && (w.Due == null || w.Due <= clock.GetUtcNow())).OrderBy(w => w.Kind == "command" && w.Payload.Text("kind") == "timeout.release" ? 0 : w.Kind == "welcome" ? 1 : 2).Take(100).ToArray();
                    foreach (var entry in work) {
                        if (!(new[] { "gateway.join", "gateway.reaction", "gateway.nickname", "gateway.rank", "gateway.trigger", "command", "join", "welcome", "moderation", "reviewed.moderation", "cleanup", "report", "evidence", "notify.orbat" }.Contains(entry.Kind) || entry.Kind.StartsWith("invalidation."))) continue;
                        if (!apiAvailable && entry.Kind is not "join" and not "welcome") continue;
                        try {
                            using var actionWindow = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            actionWindow.CancelAfter(config.FreshnessRemaining > TimeSpan.Zero ? config.FreshnessRemaining : TimeSpan.Zero);
                            await Execute(entry, actionWindow.Token);
                        }
                        catch (Exception e) when (e is ApiFailure or ActionFailure) {
                            Log(e);
                            if (e is ApiFailure) { apiAvailable = false; break; }
                            var action = (ActionFailure)e;
                            if (action.Code == "configuration_stale") break;
                            var latest = (await store.Read(ct)).Work.GetValueOrDefault(entry.Id);
                            if (latest?.Phase is "done" or "failed" or "superseded") continue;
                            var attempt = Math.Min(entry.Attempts + 1, 6);
                            if (action.Retryable && !action.Uncertain && attempt < 6) await store.Put(entry with { Attempts = attempt, Due = clock.GetUtcNow() + RetryPolicy.Delay(config.Current!.Settings, attempt - 1, action.Wait, Random.Shared.NextDouble()) }, ct);
                            else {
                                await roles.ReportFailure(entry, action.Code, ct);
                                if (entry.Kind == "moderation" && !action.Uncertain) await moderation.ReportFailure(entry, ct);
                                var reconcileModeration = (entry.Kind is "moderation" or "reviewed.moderation") && action.Uncertain;
                                await store.Put((latest ?? entry) with { Phase = reconcileModeration ? "uncertain" : "failed", Attempts = attempt, ErrorCode = action.Code, Due = reconcileModeration ? clock.GetUtcNow() + RetryPolicy.Delay(config.Current!.Settings, attempt - 1, action.Wait, Random.Shared.NextDouble()) : null }, ct);
                            }
                        }
                    }
                    if (apiAvailable && clock.GetUtcNow() >= nextReconcile) {
                        nextReconcile = clock.GetUtcNow().AddSeconds(config.Current!.Settings.ReconcileSeconds);
                        await announcements.Reconcile(ct);
                        await moderation.Reconcile(ct);
                        foreach (var member in await website.All<DiscordMember>("discord/members", ct)) await Queue("gateway.rank", new { member = member.DiscordId }, "reconcile:" + clock.GetUtcNow().ToUnixTimeSeconds() + ":" + member.DiscordId, ct);
                    }
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { /* refused lease: preserve claim/effects for reconciliation */ }
            catch (Exception e) when (e is ApiFailure or ActionFailure or Discord.Net.HttpException) { Log(e); if (e is ApiFailure) apiAvailable = false; }
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }
    private async Task Execute(JournalEntry entry, CancellationToken ct)
    {
        if (entry.Kind.StartsWith("gateway.") && entry.Payload.Text("guild") is { Length: > 0 } guild && guild != config.Current!.Settings.GuildId) { await store.Put(entry with { Phase = "done" }, ct); return; }
        switch (entry.Kind) {
            case "gateway.join": await roles.Join(entry.Payload.Text("member"), entry.Id, ct); break;
            case "gateway.reaction": await roles.Reaction(entry.Payload.Text("member"), entry.Payload.Text("channel"), entry.Payload.Text("message"), entry.Payload.Text("emoji"), entry.Payload.Flag("add"), entry.Id, ct); break;
            case "gateway.nickname":
                await roles.NicknameChanged(entry.Payload.Text("member"), entry.Payload.TryGetProperty("nickname", out var nickname) ? nickname.GetString() : null,
                    entry.Id, ct, entry.Payload.Number("observedRevision", -1), entry.Payload.Number("observedUserId", -1));
                break;
            case "gateway.rank": await roles.Sync(entry.Payload.Text("member"), entry.Id, ct); break;
            case "gateway.trigger":
                var message = await discord.Message(entry.Payload.Text("channel"), entry.Payload.Text("message"), ct);
                if (message != null) await moderation.Trigger(message, ct); break;
            case "command": await commands.Run(entry, ct); return;
            case "join": await roles.AssignJoin(entry, ct); return;
            case "welcome": await roles.Welcome(entry, ct); return;
            case "reviewed.moderation":
                if (entry.Phase is "executing" or "uncertain") await moderation.Punish(entry, ct);
                break;
            case "moderation": await moderation.Punish(entry, ct); return;
            case "cleanup": await moderation.RetryCleanup(entry, ct); return;
            case "evidence": await moderation.UploadPending(entry, ct); return;
            case "notify.orbat":
                if (!await notifications.Orbat(entry, ct)) return;
                break;
            case "report": await roles.ReplayReport(entry, ct); return;
            case "invalidation.discord": await config.Verify(ct); break;
            case "invalidation.rank": case "invalidation.member":
                var ev = entry.Payload.Deserialize<DomainEvent>(Wire.Json)!;
                var discordId = ev.Payload.Text("discordUserId");
                if (discordId.Length > 0) {
                    var linked = (await website.All<DiscordMember>("discord/members?discordId=" + discordId, ct)).FirstOrDefault();
                    if (linked != null) {
                        if (entry.Kind == "invalidation.rank") await notifications.Promotion(entry.Id, ev, linked, ct);
                        await roles.Sync(discordId, entry.Id, ct);
                    } else await roles.ForgetLink(discordId, ct);
                } else foreach (var member in await website.All<DiscordMember>("discord/members", ct)) await roles.Sync(member.DiscordId, entry.Id + ":" + member.DiscordId, ct);
                break;
            case "invalidation.orbat":
                nextReconcile = clock.GetUtcNow().AddSeconds(config.Current!.Settings.UpdateBatchSeconds); break;
            case "invalidation.training":
                await notifications.Training(entry.Payload.Deserialize<DomainEvent>(Wire.Json)!, clock, ct); break;
            default: return; // effect/receipt records are handled by their owning coordinator, never replayed as commands
        }
        await store.Put(entry with { Phase = "done" }, ct);
    }
    private static void Log(Exception e, string stage = "worker") => Console.Error.WriteLine(Wire.Element(new { timestamp = DateTimeOffset.UtcNow, stage, code = e is ApiFailure af ? af.Code : e is ActionFailure action ? action.Code : "discord_error", correlationId = e is ApiFailure api ? api.CorrelationId : null }).GetRawText());
}
