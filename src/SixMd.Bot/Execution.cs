using System.Text.Json;
using System.Collections.Concurrent;
namespace SixMd.Bot;

public sealed class KeyedLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> memberFences = new();
    public CancellationToken MemberToken(string member) => memberFences.GetOrAdd(member, _ => new()).Token;
    public void CancelMember(string member) => memberFences.GetOrAdd(member, _ => new()).Cancel();
    public async Task<IDisposable> Acquire(string key, CancellationToken ct) { var s = locks.GetOrAdd(key, _ => new(1, 1)); await s.WaitAsync(ct); return new Releaser(s); }
    private sealed class Releaser(SemaphoreSlim s) : IDisposable { public void Dispose() => s.Release(); }
}
public sealed class Effects(IDiscord discord, StateStore store, TimeProvider clock)
{
    private readonly KeyedLocks writes = new();

    private async Task<string> Confirm(JournalEntry entry, string channel, string id, CancellationToken ct)
    {
        await store.Put(entry with { Phase = "done", Result = Wire.Element(new { messageId = id, channelId = channel }) }, ct);
        return id;
    }

    private async Task<string> FindSent(JournalEntry entry, string channel, string marker, CancellationToken ct)
    {
        // Only our own messages expose a marker through the Discord adapter.
        var since = DateTimeOffset.Parse(entry.Payload.Text("startedAt")).AddMinutes(-1);
        string? found = null;
        await foreach (var existing in discord.History(channel, since, ct)) {
            if (existing.Marker != marker) continue;
            if (found != null) throw new ActionFailure("uncertain_message", uncertain: true);
            found = existing.Id;
        }
        // Deletion, visibility and replication delays can all hide a successful send.
        if (found == null) throw new ActionFailure("uncertain_message", uncertain: true);
        return await Confirm(entry, channel, found, ct);
    }

    public async Task<string> SendOnce(string key, string channel, OutgoingMessage message, CancellationToken ct)
    {
        using var held = await writes.Acquire(channel, ct);
        var state = await store.Read(ct);
        if (state.Work.TryGetValue(key, out var prior)) {
            if (prior.Payload.Text("channel", channel) != channel || prior.Payload.Text("marker", message.Marker) != message.Marker)
                throw new ActionFailure("message_target_changed", uncertain: true);
            if (prior.Result is { } result && result.Text("messageId") is { Length: > 0 } id) return id;
            if (prior.Phase is "executing" or "uncertain") return await FindSent(prior, channel, message.Marker, ct);
        }
        var entry = new JournalEntry(key, "message.effect", Wire.Element(new { channel, marker = message.Marker, startedAt = clock.GetUtcNow() }), "executing");
        await store.Put(entry, ct);
        string sent;
        try { sent = await discord.Send(channel, message, ct); }
        catch (ActionFailure failure) when (!failure.Uncertain) {
            await store.Put(entry with { Phase = "rejected" }, CancellationToken.None);
            throw;
        }
        catch (ActionFailure) {
            await store.Put(entry with { Phase = "uncertain" }, CancellationToken.None);
            return await FindSent(entry, channel, message.Marker, ct);
        }
        return await Confirm(entry, channel, sent, ct);
    }
}
public sealed class OutageAlerts(IDiscord discord, StateStore store, string recipient, TimeProvider clock)
{
    public async Task Update(bool healthy, bool stale, CancellationToken ct)
    {
        var state = await store.Read(ct); var incident = state.Outage;
        var lastVerified = state.Configuration?.VerifiedAt.ToString("O") ?? "never";
        if (!healthy && (incident == null || incident.RecoveryDelivered)) { incident = new(clock.GetUtcNow()); await store.Change(s => s.Outage = incident, ct); }
        if (incident == null) return;
        if (healthy && !incident.Recovered) { incident = incident with { Recovered = true, Attempts = 0 }; await store.Change(s => s.Outage = incident, ct); }
        if (incident.Attempts >= 6 || incident.NextAttemptAt > clock.GetUtcNow()) return;
        string? content = healthy && !incident.RecoveryDelivered ? $"6MD website recovered. Incident began {incident.StartedAt:O}. Current configuration and state are being verified." : !healthy && !incident.InitialDelivered ? $"6MD website/configuration unavailable since {incident.StartedAt:O}. Last successful policy verification: {lastVerified}. Website interactions are unavailable; automated mutations pause when verified policy expires." : !healthy && stale && !incident.StaleDelivered ? $"6MD verified policy expired. Automated moderation, role and nickname changes are paused. Incident began {incident.StartedAt:O}." : null;
        if (content == null || !discord.Connected) return;
        try {
            await discord.DirectMessage(recipient, content, MessageCard.From(state.Configuration?.Snapshot.Settings), ct);
            await store.Change(s => s.Outage = healthy ? incident with { RecoveryDelivered = true } : !incident.InitialDelivered ? incident with { InitialDelivered = true, Attempts = 0 } : incident with { StaleDelivered = true, Attempts = 0 }, ct);
        } catch (ActionFailure failure) {
            var attempt = incident.Attempts + 1;
            var delay = state.Configuration != null ? RetryPolicy.Delay(state.Configuration.Snapshot.Settings, attempt - 1, failure.Wait, Random.Shared.NextDouble()) : TimeSpan.FromSeconds(new[] { 5, 15, 60, 300, 900 }[Math.Min(attempt - 1, 4)]);
            await store.Change(s => s.Outage = incident with { Attempts = attempt, NextAttemptAt = clock.GetUtcNow() + delay }, ct);
        }
    }
}
public sealed record DomainEvent(string Id, string Type, DateTimeOffset OccurredAt, JsonElement Payload);
public sealed class EventPoller(IWebsite website, StateStore store)
{
    public static readonly string[] Aggregates = ["rank", "orbat", "training", "discord", "member"];
    public async Task Poll(string aggregate, CancellationToken ct)
    {
        var state = await store.Read(ct); var cursor = state.Cursors.GetValueOrDefault(aggregate, "0");
        var page = await website.Send<DomainEvent[]>(HttpMethod.Get, $"events?aggregate={aggregate}&cursor={cursor}&limit=100", null, ct);
        var resume = page.Meta.ResumeCursor ?? throw new ApiFailure(502, "missing_resume_cursor", null);
        if (!long.TryParse(resume, out var n) || n < 0 || resume != n.ToString(System.Globalization.CultureInfo.InvariantCulture) || n < long.Parse(cursor)) throw new ApiFailure(502, "invalid_resume_cursor", null);
        if (page.Data.Length > 0 && page.Data[^1].Id != resume || page.Data.Length == 0 && resume != cursor) throw new ApiFailure(502, "invalid_resume_cursor", null);
        long previousId = long.Parse(cursor);
        foreach (var ev in page.Data) { if (!long.TryParse(ev.Id, out var eventId) || eventId <= previousId || eventId > n) throw new ApiFailure(502, "invalid_event_order", null); previousId = eventId; }
        // Inbox insertion and feed progress form one durable transaction. Invalidations remain queued across restarts.
        await store.Change(s => {
            foreach (var ev in page.Data) {
                if (!long.TryParse(ev.Id, out var id) || id <= long.Parse(cursor) || id > n) throw new ApiFailure(502, "invalid_event_id", null);
                var key = "event:" + aggregate + ":" + ev.Id;
                if (!s.Work.ContainsKey(key)) s.Work[key] = new(key, "invalidation." + aggregate, Wire.Element(ev));
            }
            s.Cursors[aggregate] = resume;
        }, ct);
    }
}
public sealed class LeaseScope : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationTokenSource timerStop = new();
    private readonly Task renewal;
    public CancellationToken Token => lifetime.Token;
    public LeaseScope(IWebsite website, DiscordClaimedCommand claim, CancellationToken ct)
    {
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        renewal = Task.Run(async () => {
            try { while (true) { await Task.Delay(TimeSpan.FromSeconds(45), timerStop.Token); await website.Post<JsonElement>($"discord/commands/{claim.Id}/lease", new { claimToken = claim.ClaimToken, generation = claim.Generation }, lifetime.Token); } }
            catch (OperationCanceledException) when (timerStop.IsCancellationRequested) { }
            catch { await lifetime.CancelAsync(); }
        }, CancellationToken.None);
    }
    public async ValueTask DisposeAsync() { await timerStop.CancelAsync(); await renewal; lifetime.Dispose(); timerStop.Dispose(); }
}
