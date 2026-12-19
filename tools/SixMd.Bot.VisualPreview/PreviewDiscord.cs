using SixMd.Bot;
using System.Text.Json;
namespace SixMd.Bot.VisualPreview;

public sealed class PreviewDiscord(IDiscord real, string recipient, string runId, string manifestPath) : IDiscord
{
    public string Label { get; set; } = "Gallery";
    public List<object> Deliveries { get; } = File.Exists(manifestPath)
        ? JsonDocument.Parse(File.ReadAllText(manifestPath)).RootElement.GetProperty("deliveries").EnumerateArray().Select(e => (object)e.Clone()).ToList() : [];
    public bool Connected => real.Connected;
    public string GuildName(string guild) => real.GuildName(guild);
    private void Save(string route, string? id = null) {
        Deliveries.Add(new { kind = Label, route, messageId = id });
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new { runId, deliveries = Deliveries }, new JsonSerializerOptions { WriteIndented = true }));
    }
    private OutgoingMessage Mark(OutgoingMessage message) => message with { Content = $"**[VISUAL TEST · {runId} · {Label}]**\n" + message.Content,
        MentionUsers = [], MentionRoles = [], MentionEveryone = false, InteractionPrefix = "visual:" + runId + ":" };
    public async Task<string> Send(string channel, OutgoingMessage message, CancellationToken ct) { var id = await real.Send(channel, Mark(message), ct); Save(channel, id); return id; }
    public async Task Edit(string channel, string id, OutgoingMessage message, CancellationToken ct) { await real.Edit(channel, id, Mark(message), ct); Save(channel, id); }
    public async Task DirectMessage(string member, string text, MessageCard card, CancellationToken ct) {
        if (member != recipient) throw new InvalidOperationException("Preview DMs may target only the test recipient.");
        await real.DirectMessage(member, $"**[VISUAL TEST · {runId} · {Label}]**\n" + text, card, ct); Save("dm");
    }
    public Task<bool> IsBanned(string guild, string member, CancellationToken ct) => throw new InvalidOperationException("Preview moderation is disabled.");
    public Task<MemberState?> Member(string guild, string member, CancellationToken ct) => real.Member(guild, member, ct);
    public Task<Inventory> Observe(DiscordSettings settings, CancellationToken ct) => real.Observe(settings, ct);
    public Task<MessageState?> Message(string channel, string id, CancellationToken ct) => real.Message(channel, id, ct);
    public Task AddReactions(string channel, string id, string[] emojis, CancellationToken ct) => real.AddReactions(channel, id, emojis, ct);
    public void ValidateMenuRole(string guild, string role) => throw new InvalidOperationException("Preview role mutations are disabled.");
    public Task SetRole(string g, string m, string r, bool a, bool s, CancellationToken c) => throw new InvalidOperationException("Preview role mutations are disabled.");
    public Task SetNickname(string g, string m, string n, CancellationToken c) => throw new InvalidOperationException("Preview nickname mutations are disabled.");
    public Task Ban(string g, string m, CancellationToken c) => throw new InvalidOperationException("Preview moderation is disabled.");
    public Task Timeout(string g, string m, DateTimeOffset? u, CancellationToken c) => throw new InvalidOperationException("Preview moderation is disabled.");
    public Task<TimeoutDispatch> ApplyTimeout(string g, string m, TimeSpan d, Func<TimeoutDispatch, Task> b, CancellationToken c) => throw new InvalidOperationException("Preview moderation is disabled.");
    public Task Delete(string c, string i, CancellationToken t) => throw new InvalidOperationException("Preview message deletion is disabled.");
    public Task<HistoryCoverage> DiscoverHistory(string g, CancellationToken c) => throw new InvalidOperationException("Preview evidence collection is disabled.");
    public IAsyncEnumerable<MessageState> History(string c, DateTimeOffset s, CancellationToken t) => throw new InvalidOperationException("Preview evidence collection is disabled.");
    public Task<string[]> Members(string g, CancellationToken c) => throw new InvalidOperationException("Preview bulk execution is disabled.");
}
