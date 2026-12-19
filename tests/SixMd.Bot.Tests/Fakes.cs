using SixMd.Bot;
using System.Text.Json;
namespace SixMd.Bot.Tests;
internal sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-10-04T12:00:00Z");
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(int seconds) => Now = Now.AddSeconds(seconds);
}
internal sealed class FakeWebsite : IWebsite
{
    public static List<object> ContractRequests { get; } = [];
    public List<(string Method, string Path, JsonElement Body, string? Key)> Requests { get; } = [];
    public Func<HttpMethod, string, object?, string?, object?> Handler { get; set; } = (_, _, _, _) => new { };
    public async Task<ApiPage<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? idempotencyKey = null)
    {
        ct.ThrowIfCancellationRequested(); await Task.CompletedTask;
        Requests.Add((method.Method, path, Wire.Element(body ?? new { }), idempotencyKey));
        ContractRequests.Add(new { method = method.Method, path, body = body == null ? (JsonElement?)null : Wire.Element(body), idempotencyKey });
        var result = Handler(method, path, body, idempotencyKey);
        if (result is ApiPage<T> page) return page;
        return new(Wire.Element(result!).Deserialize<T>(Wire.Json)!, new());
    }
}
internal sealed class FakeDiscord : IDiscord
{
    public bool Connected => true;
    public string GuildName(string guild) => "Test guild";
    public List<string> Calls { get; } = [];
    public List<OutgoingMessage> Outgoing { get; } = [];
    public Dictionary<string, MemberState> Users { get; } = new();
    public Dictionary<string, MessageState> Messages { get; } = new();
    public HashSet<string> FailRoles { get; } = [];
    public bool RejectNextWrite { get; set; }
    public bool FailEditAfterEffect { get; set; }
    public bool FailSendAfterEffect { get; set; }
    public bool FailDelete { get; set; }
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    public bool FailTimeoutAfterEffect { get; set; }
    public HashSet<string> Bans { get; } = [];
    public Func<string, bool>? UnsafeRole { get; set; }
    public Inventory Inventory { get; set; } = new([], [new("100000000000000011", "chat", true)], [], DateTimeOffset.Parse("2026-10-04T12:00:00Z"), []);
    public HistoryCoverage? Coverage { get; set; }
    public Task<HistoryCoverage> DiscoverHistory(string guild, CancellationToken ct) => Task.FromResult(Coverage ?? new HistoryCoverage(Inventory.Channels, []));
    public Task<Inventory> Observe(DiscordSettings s, CancellationToken ct) => Task.FromResult(Inventory);
    public Task<MemberState?> Member(string guild, string member, CancellationToken ct) => Task.FromResult(Users.GetValueOrDefault(member));
    public Task<string[]> Members(string guild, CancellationToken ct) => Task.FromResult(Users.Keys.ToArray());
    public Task<bool> IsBanned(string guild, string member, CancellationToken ct) => Task.FromResult(Bans.Contains(member));
    public Dictionary<string, TimeSpan> RoleWaits { get; } = new();
    public void ValidateMenuRole(string guild, string role)
    {
        if (UnsafeRole?.Invoke(role) == true) throw new ActionFailure("role_unsafe");
    }
    public Task SetRole(string guild, string member, string role, bool add, bool selfService, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Calls.Add($"role:{member}:{role}:{add}");
        if (UnsafeRole?.Invoke(role) == true) throw new ActionFailure("role_unsafe");
        if (RoleWaits.TryGetValue(role, out var wait)) throw new ActionFailure("rate_limited", true, wait);
        if (FailRoles.Contains(role)) throw new ActionFailure("discord_unreachable", true);
        var user = Users[member]; Users[member] = user with { Roles = add ? user.Roles.Append(role).Distinct().ToArray() : user.Roles.Where(r => r != role).ToArray() }; return Task.CompletedTask;
    }
    public Task SetNickname(string guild, string member, string nickname, CancellationToken ct) { Calls.Add("nickname:" + nickname); Users[member] = Users[member] with { Nickname = nickname }; return Task.CompletedTask; }
    public Task Ban(string guild, string member, CancellationToken ct) { Calls.Add("ban:" + member); Bans.Add(member); Users.Remove(member); return Task.CompletedTask; }
    public async Task<TimeoutDispatch> ApplyTimeout(string guild, string member, TimeSpan duration, Func<TimeoutDispatch, Task> beforeDispatch, CancellationToken ct) {
        var at = Now(); var dispatch = new TimeoutDispatch(at, at + duration); await beforeDispatch(dispatch); await Timeout(guild, member, dispatch.TimeoutUntil, ct); return dispatch;
    }
    public Task Timeout(string guild, string member, DateTimeOffset? until, CancellationToken ct) { Calls.Add("timeout:" + until?.ToString("O")); Users[member] = Users[member] with { TimeoutUntil = until }; if (FailTimeoutAfterEffect) { FailTimeoutAfterEffect = false; throw new ActionFailure("discord_timeout", true, uncertain: true); } return Task.CompletedTask; }
    public Task<MessageState?> Message(string channel, string id, CancellationToken ct) => Task.FromResult(Messages.GetValueOrDefault(id));
    public async IAsyncEnumerable<MessageState> History(string channel, DateTimeOffset since, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) { await Task.CompletedTask; foreach (var m in Messages.Values.ToArray().Where(m => m.ChannelId == channel && m.SentAt >= since)) { ct.ThrowIfCancellationRequested(); yield return m; } }
    public Task<string> Send(string channel, OutgoingMessage outgoing, CancellationToken ct) {
        if (RejectNextWrite) { RejectNextWrite = false; throw new ActionFailure("discord_rate_limit", true); }
        Outgoing.Add(outgoing); Calls.Add("send:" + channel); var id = (100000000000000100UL + (ulong)Messages.Count).ToString();
        Messages[id] = new(id, channel, "100000000000000002", outgoing.Content, DateTimeOffset.Parse("2026-10-04T12:00:00Z"), [], outgoing.Marker);
        if (FailSendAfterEffect) { FailSendAfterEffect = false; throw new ActionFailure("discord_timeout", true, uncertain: true); } return Task.FromResult(id);
    }
    public Task Edit(string channel, string id, OutgoingMessage outgoing, CancellationToken ct) {
        if (!Messages.ContainsKey(id)) throw new ActionFailure("message_missing");
        if (RejectNextWrite) { RejectNextWrite = false; throw new ActionFailure("discord_rate_limit", true); }
        Outgoing.Add(outgoing); Calls.Add("edit:" + id);
        Messages[id] = Messages[id] with { Content = outgoing.Content, Marker = outgoing.Marker, EditedAt = Now() };
        if (FailEditAfterEffect) { FailEditAfterEffect = false; throw new ActionFailure("discord_timeout", true, uncertain: true); }
        return Task.CompletedTask;
    }
    public Task AddReactions(string channel, string id, string[] emojis, CancellationToken ct) { Calls.Add("reactions:" + id); return Task.CompletedTask; }
    public Task Delete(string channel, string id, CancellationToken ct) { Calls.Add("delete:" + id); if (FailDelete) throw new ActionFailure("permission_denied"); Messages.Remove(id); return Task.CompletedTask; }
    public List<(string Member, string Content)> DirectMessages { get; } = [];
    public Func<string, ActionFailure?>? DmFailure { get; set; }
    public Task DirectMessage(string member, string content, MessageCard card, CancellationToken ct)
    {
        Calls.Add("dm:" + member);
        if (DmFailure?.Invoke(member) is { } failure) throw failure;
        DirectMessages.Add((member, card.Build(content).Description));
        return Task.CompletedTask;
    }
}
internal sealed class Fixture : IDisposable
{
    public const string Guild = "100000000000000001", Member = "100000000000000003", Channel = "100000000000000011", Role1 = "100000000000000021", Role2 = "100000000000000022";
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "sixmd-tests-" + Guid.NewGuid().ToString("N"));
    public StateStore Store { get; private set; }
    public FakeWebsite Website { get; } = new();
    public FakeDiscord Discord { get; } = new();
    public FakeClock Clock { get; } = new();
    public ConfigurationManager Config { get; private set; }
    public DiscordConfig Snapshot { get; set; }
    public Effects Effects { get; private set; }
    public KeyedLocks Locks { get; } = new();
    public RolesAndNames Roles { get; private set; }
    public Fixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "settings-defaults.json");
        var settings = JsonSerializer.Deserialize<DiscordSettings>(File.ReadAllText(path), Wire.Json)! with { GuildId = Guild, WebsiteUrl = "https://website.invalid", WelcomeEnabled = true, WelcomeChannelId = Channel, DefaultRoleIds = [Role1, Role2] };
        Snapshot = new() { SchemaVersion = 2, Revision = 7, Settings = settings };
        Website.Handler = (_, requestPath, _, _) => requestPath == "discord/config" ? Snapshot : requestPath.StartsWith("discord/members") || requestPath.StartsWith("ranks/discord-roles") ? Array.Empty<object>() : new { };
        Discord.Now = Clock.GetUtcNow;
        Discord.Users[Member] = new(Member, "Member", null, [], null);
        Store = new(DirectoryPath); Config = new(Website, Store, Discord, Clock); Effects = new(Discord, Store, Clock); Roles = new(Website, Discord, Store, Config, Effects, Locks, Clock);
    }
    public async Task Ready() => await Config.Verify(default);
    public async Task Restart() { Store.Dispose(); Store = new(DirectoryPath); Config = new(Website, Store, Discord, Clock); await Config.LoadCache(default); Effects = new(Discord, Store, Clock); Roles = new(Website, Discord, Store, Config, Effects, Locks, Clock); }
    public void Dispose() { Store.Dispose(); Directory.Delete(DirectoryPath, true); }
}
