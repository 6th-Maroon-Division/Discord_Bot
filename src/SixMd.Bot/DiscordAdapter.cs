using Discord;
using Discord.Net;
using Discord.WebSocket;
using System.Net;
using System.Text.Json;
namespace SixMd.Bot;
public sealed record MemberState(string Id, string DisplayName, string? Nickname, string[] Roles, DateTimeOffset? TimeoutUntil, bool Banned = false, bool IsOwner = false);
public sealed record AttachmentData(string Name, string ContentType, string Url, long Size);
public sealed record MessageState(string Id, string ChannelId, string AuthorId, string Content, DateTimeOffset SentAt, AttachmentData[] Attachments, string? Marker = null, DateTimeOffset? EditedAt = null);
public sealed record OutgoingMessage(string Content, string Marker, string[] MentionUsers, string[] MentionRoles, bool MentionEveryone = false, byte[]? Image = null, string? ImageName = null, int? OrbatId = null, string? OrbatUrl = null, bool Signup = false, bool Availability = false, string? Title = null, string? Summary = null, string? Schedule = null, string? InteractionPrefix = null, MessageCard? Card = null);
public interface IDiscord
{
    bool Connected { get; }
    string GuildName(string guild);
    Task<Inventory> Observe(DiscordSettings settings, CancellationToken ct);
    Task<HistoryCoverage> DiscoverHistory(string guild, CancellationToken ct);
    Task<MemberState?> Member(string guild, string member, CancellationToken ct);
    Task<bool> IsBanned(string guild, string member, CancellationToken ct);
    Task<string[]> Members(string guild, CancellationToken ct);
    void ValidateMenuRole(string guild, string role);
    Task SetRole(string guild, string member, string role, bool add, bool selfService, CancellationToken ct);
    Task SetNickname(string guild, string member, string nickname, CancellationToken ct);
    Task Ban(string guild, string member, CancellationToken ct);
    Task<TimeoutDispatch> ApplyTimeout(string guild, string member, TimeSpan duration, Func<TimeoutDispatch, Task> beforeDispatch, CancellationToken ct);
    Task Timeout(string guild, string member, DateTimeOffset? until, CancellationToken ct);
    Task<MessageState?> Message(string channel, string message, CancellationToken ct);
    IAsyncEnumerable<MessageState> History(string channel, DateTimeOffset since, CancellationToken ct);
    Task<string> Send(string channel, OutgoingMessage message, CancellationToken ct);
    Task Edit(string channel, string id, OutgoingMessage message, CancellationToken ct);
    Task AddReactions(string channel, string id, string[] emoji, CancellationToken ct);
    Task Delete(string channel, string id, CancellationToken ct);
    Task DirectMessage(string member, string content, MessageCard card, CancellationToken ct);
}
public sealed class DiscordNetAdapter(DiscordSocketClient client, DiscordTimeoutTransport timeoutTransport) : IDiscord
{
    public bool Connected => client.ConnectionState == ConnectionState.Connected;
    public string GuildName(string guild) => Guild(guild).Name;
    private static ulong Id(string value) => ulong.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    private static RequestOptions Options(CancellationToken ct) => new() { CancelToken = ct, RetryMode = RetryMode.RetryRatelimit, Timeout = null };
    private SocketGuild Guild(string id) => client.GetGuild(Id(id)) ?? throw new ActionFailure("guild_missing");
    private async Task<IMessageChannel> Channel(string id, CancellationToken ct) => (await Call(() => client.Rest.GetChannelAsync(Id(id), Options(ct)))) as IMessageChannel ?? throw new ActionFailure("channel_missing");
    private ChannelPermissions ChannelPermissions(IGuildChannel channel)
    {
        var g = Guild(channel.GuildId.ToString());
        if (channel is Discord.Rest.RestThreadChannel thread) {
            var parent = g.GetChannel(thread.ParentChannelId) ?? throw new ActionFailure("thread_parent_missing");
            return g.CurrentUser.GetPermissions(parent);
        }
        return g.CurrentUser.GetPermissions(channel);
    }
    private async Task<bool> ThreadWritable(IThreadChannel thread, CancellationToken ct)
    {
        var p = ChannelPermissions(thread); var joined = thread.HasJoined;
        if (thread.Type == ThreadType.PrivateThread && !joined && !p.ManageThreads && thread is Discord.Rest.RestThreadChannel rest) {
            try { joined = await Call(() => rest.GetUserAsync(client.CurrentUser.Id, Options(ct))) != null; }
            catch (ActionFailure e) when (e.Code == "resource_missing") { joined = false; }
        }
        return ThreadCoverage.CanWrite(p.ViewChannel, p.SendMessagesInThreads, thread.IsArchived, thread.IsLocked, p.ManageThreads, thread.Type == ThreadType.PrivateThread, joined);
    }
    private async Task GuardThreadWrite(IMessageChannel channel, CancellationToken ct)
    {
        if (channel is IThreadChannel thread && !await ThreadWritable(thread, ct)) throw new ActionFailure(thread.IsArchived ? "thread_archived" : "thread_permission_missing");
    }
    private sealed class ThreadSource(Dictionary<string, IThreadContainerChannel> parents) : IThreadSource
    {
        public async IAsyncEnumerable<InventoryItem> List(ThreadParent parent, ThreadList list, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var channel = parents[parent.Id];
            if (list == ThreadList.Active) {
                foreach (var thread in await channel.GetActiveThreadsAsync(Options(ct))) { ct.ThrowIfCancellationRequested(); yield return new(thread.Id.ToString(), thread.Name, true); }
                yield break;
            }
            DateTimeOffset? before = null;
            while (true) {
                ct.ThrowIfCancellationRequested();
                var page = await (list switch {
                    ThreadList.PublicArchived => channel.GetPublicArchivedThreadsAsync(100, before, Options(ct)),
                    ThreadList.PrivateArchived => channel.GetPrivateArchivedThreadsAsync(100, before, Options(ct)),
                    _ => channel.GetJoinedPrivateArchivedThreadsAsync(100, before, Options(ct))
                });
                foreach (var thread in page) yield return new(thread.Id.ToString(), thread.Name, true);
                if (page.Count < 100) yield break;
                // This SDK exposes a timestamp cursor for the joined-private endpoint, whose
                // Discord cursor is a snowflake. Do not invent a cursor and silently skip pages.
                if (list == ThreadList.JoinedPrivateArchived) throw new ActionFailure("joined_thread_pagination_limited");
                var next = page.Min(t => t.ArchiveTimestamp);
                if (before != null && next >= before) throw new ActionFailure("thread_cursor_stalled");
                before = next;
            }
        }
    }
    private Issue[] coverageIssues = [];
    public async Task<HistoryCoverage> DiscoverHistory(string guild, CancellationToken ct)
    {
        var g = Guild(guild);
        var parents = g.Channels.Where(c => c is IThreadContainerChannel && c is not IThreadChannel).ToArray();
        var sources = parents.ToDictionary(c => c.Id.ToString(), c => (IThreadContainerChannel)c);
        var descriptors = parents.Select(c => { var p = g.CurrentUser.GetPermissions(c); return new ThreadParent(c.Id.ToString(), p.ViewChannel && p.ReadMessageHistory, p.ManageThreads, c.ChannelType == ChannelType.Text); });
        var channels = g.Channels.Where(c => c is IMessageChannel && c is not IThreadChannel).Select(c => new InventoryItem(c.Id.ToString(), c.Name, g.CurrentUser.GetPermissions(c).ManageMessages));
        var result = await ThreadCoverage.Discover(channels, descriptors, new ThreadSource(sources), ct);
        coverageIssues = result.Issues;
        return result;
    }
    private async Task<IGuildUser> User(string guild, string id, CancellationToken ct) => await ((IGuild)Guild(guild)).GetUserAsync(Id(id), CacheMode.AllowDownload, Options(ct)) ?? throw new ActionFailure("member_missing");
    private static bool Dangerous(IRole role) => role.Permissions.Administrator || role.Permissions.ManageRoles || role.Permissions.BanMembers || role.Permissions.KickMembers || role.Permissions.ModerateMembers || role.Permissions.ManageGuild || role.Permissions.ManageChannels || role.Permissions.ManageWebhooks || role.Permissions.ManageNicknames || role.Permissions.ManageMessages || role.Permissions.ManageThreads || role.Permissions.ViewAuditLog;
    private bool RoleSafe(SocketGuild g, IRole role, bool selfService) => g.CurrentUser.GuildPermissions.ManageRoles && !role.IsManaged && role.Id != g.Id && role.Position < g.CurrentUser.Hierarchy && (!selfService || !Dangerous(role));
    private async Task GuardUser(string guild, string id, GuildPermission permission, CancellationToken ct)
    {
        var g = Guild(guild); var u = await User(guild, id, ct);
        var ownerRoleChange = u.Id == g.OwnerId && permission == GuildPermission.ManageRoles;
        if (!g.CurrentUser.GuildPermissions.Has(permission) || !ownerRoleChange && (u.Id == g.OwnerId || u.RoleIds.Select(r => g.GetRole(r)?.Position ?? 0).DefaultIfEmpty().Max() >= g.CurrentUser.Hierarchy) || permission == GuildPermission.ModerateMembers && u.GuildPermissions.Administrator) throw new ActionFailure("permission_denied");
    }
    private static async Task<T> Call<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (HttpException e) { throw new ActionFailure(e.HttpCode switch { HttpStatusCode.Forbidden => "permission_denied", HttpStatusCode.NotFound => "resource_missing", HttpStatusCode.TooManyRequests => "discord_rate_limit", _ => "discord_http_error" }, (int)e.HttpCode >= 500 || (int)e.HttpCode == 429, uncertain: (int)e.HttpCode >= 500); }
        catch (HttpRequestException) { throw new ActionFailure("discord_unreachable", true, uncertain: true); }
        catch (TimeoutException) { throw new ActionFailure("discord_timeout", true, uncertain: true); }
    }
    private static Task Call(Func<Task> action) => Call(async () => { await action(); return true; });
    public async Task<Inventory> Observe(DiscordSettings s, CancellationToken ct)
    {
        await Task.CompletedTask; ct.ThrowIfCancellationRequested(); var g = Guild(s.GuildId);
        var roles = g.Roles.Select(r => new InventoryItem(r.Id.ToString(), r.Name, RoleSafe(g, r, false))).ToArray();
        // Discord.Net may expose unknown types as plain SocketGuildChannel with
        // ChannelType.Text. Resolving permissions on that placeholder throws.
        var channels = g.Channels.Select(c => {
            if (c is not IMessageChannel) return new InventoryItem(c.Id.ToString(), c.Name, false);
            var p = g.CurrentUser.GetPermissions(c);
            return new InventoryItem(c.Id.ToString(), c.Name, p.ViewChannel && p.SendMessages);
        }).ToList();
        var permissions = new List<Capability> {
            new("roles.manage", g.CurrentUser.GuildPermissions.ManageRoles), new("members.nickname", g.CurrentUser.GuildPermissions.ManageNicknames), new("members.ban", g.CurrentUser.GuildPermissions.BanMembers), new("members.timeout", g.CurrentUser.GuildPermissions.ModerateMembers) };
        var issues = new List<Issue>(coverageIssues);
        foreach (var role in s.DefaultRoleIds.Concat(s.MembershipRoleIds).Concat(s.ExemptRoleIds).Concat(s.MentionRoleIds).Concat(ConfigurationManager.Menus(s).SelectMany(m => m.Entries.Select(e => e.RoleId))))
            if (g.GetRole(Id(role)) == null) issues.Add(new("role_missing", "error", ResourceId: role));
        foreach (var role in s.DefaultRoleIds.Concat(ConfigurationManager.Menus(s).SelectMany(m => m.Entries.Select(e => e.RoleId))))
            if (g.GetRole(Id(role)) is { } r && !RoleSafe(g, r, true)) issues.Add(new("role_unsafe", "error", ResourceId: role));
        foreach (var channelId in new[] { s.WelcomeChannelId, s.HoneypotChannelId, s.StaffLogChannelId, s.AnnouncementChannelId, s.TrainingNotificationChannelId, s.PromotionNotificationChannelId }.Concat(ConfigurationManager.Menus(s).Select(m => m.ChannelId)).Where(x => x.Length > 0).Distinct()) {
            IGuildChannel? channel;
            try { channel = await Call(() => client.Rest.GetChannelAsync(Id(channelId), Options(ct))) as IGuildChannel; }
            catch (ActionFailure) { issues.Add(new("channel_missing", "error", ResourceId: channelId)); continue; }
            if (channel == null || channel.GuildId != g.Id) { issues.Add(new("channel_missing", "error", ResourceId: channelId)); continue; }
            if (channel is not IMessageChannel) {
                issues.Add(new("channel_permission_missing", "error", ResourceId: channelId));
                continue;
            }
            var p = ChannelPermissions(channel);
            if (channel is IThreadChannel) channels.Add(new(channel.Id.ToString(), channel.Name, p.ViewChannel && p.SendMessagesInThreads && p.ManageMessages));
            var canSend = channel is IThreadChannel thread ? await ThreadWritable(thread, ct) : p.SendMessages;
            permissions.Add(new("channel." + channelId, p.ViewChannel && canSend && p.ReadMessageHistory && p.AttachFiles && p.EmbedLinks && p.AddReactions));
            if (!p.ViewChannel || !canSend || !p.ReadMessageHistory || !p.AttachFiles || !p.EmbedLinks || !p.AddReactions || channelId == s.HoneypotChannelId && !p.ManageMessages) issues.Add(new("channel_permission_missing", "error", ResourceId: channelId));
        }
        return new(roles, channels.DistinctBy(c => c.Id).ToArray(), permissions.DistinctBy(p => p.CapabilityName).ToArray(), DateTimeOffset.UtcNow, issues.ToArray());
    }
    public async Task<MemberState?> Member(string guild, string member, CancellationToken ct)
    {
        var g = Guild(guild);
        IGuildUser? user;
        try { user = await client.Rest.GetGuildUserAsync(g.Id, Id(member), Options(ct)); }
        catch (HttpException e) when (e.HttpCode == HttpStatusCode.NotFound) { return null; }
        if (user == null) return null;
        return new(member, user.DisplayName, user.Nickname, user.RoleIds.Select(x => x.ToString()).ToArray(), user.TimedOutUntil, IsOwner: user.Id == g.OwnerId);
    }
    public async Task<bool> IsBanned(string guild, string member, CancellationToken ct)
    {
        try { return await Guild(guild).GetBanAsync(Id(member), Options(ct)) != null; }
        catch (HttpException e) when (e.HttpCode == HttpStatusCode.NotFound) { return false; }
    }
    public async Task<string[]> Members(string guild, CancellationToken ct)
    {
        await Guild(guild).DownloadUsersAsync(); ct.ThrowIfCancellationRequested();
        return Guild(guild).Users.Where(u => !u.IsBot).Select(u => u.Id.ToString()).OrderBy(x => ulong.Parse(x)).ToArray();
    }
    private SocketRole CheckedRole(string guild, string role, bool selfService)
    {
        var g = Guild(guild);
        var r = g.GetRole(Id(role)) ?? throw new ActionFailure("role_missing");
        if (!RoleSafe(g, r, selfService)) throw new ActionFailure("role_unsafe");
        return r;
    }
    public void ValidateMenuRole(string guild, string role) => CheckedRole(guild, role, true);
    public async Task SetRole(string guild, string member, string role, bool add, bool selfService, CancellationToken ct)
    {
        var r = CheckedRole(guild, role, selfService);
        await GuardUser(guild, member, GuildPermission.ManageRoles, ct);
        var user = await User(guild, member, ct);
        await Call(() => add ? user.AddRoleAsync(r, Options(ct)) : user.RemoveRoleAsync(r, Options(ct)));
    }
    public async Task SetNickname(string guild, string member, string nickname, CancellationToken ct) { await GuardUser(guild, member, GuildPermission.ManageNicknames, ct); var user = await User(guild, member, ct); await Call(() => user.ModifyAsync(p => p.Nickname = nickname, Options(ct))); }
    public async Task Ban(string guild, string member, CancellationToken ct) { await GuardUser(guild, member, GuildPermission.BanMembers, ct); await Call(() => Guild(guild).AddBanAsync(Id(member), 0, "Website honeypot case", Options(ct))); }
    public void SetRequestTimeout(TimeSpan value) => timeoutTransport.RequestTimeout = value;
    public async Task<TimeoutDispatch> ApplyTimeout(string guild, string member, TimeSpan duration, Func<TimeoutDispatch, Task> beforeDispatch, CancellationToken ct) {
        await GuardUser(guild, member, GuildPermission.ModerateMembers, ct);
        return await timeoutTransport.Apply(guild, member, duration, beforeDispatch, ct);
    }
    public async Task Timeout(string guild, string member, DateTimeOffset? until, CancellationToken ct) { await GuardUser(guild, member, GuildPermission.ModerateMembers, ct); await timeoutTransport.Write(guild, member, until, ct); }
    private MessageState Project(IMessage m) => new(m.Id.ToString(), m.Channel.Id.ToString(), m.Author.Id.ToString(), m.Content, m.Timestamp, m.Attachments.Select(a => new AttachmentData(a.Filename, a.ContentType ?? "application/octet-stream", a.Url, a.Size)).ToArray(), m.Author.Id == client.CurrentUser.Id ? m.Embeds.FirstOrDefault()?.Footer?.Text : null, m.EditedTimestamp);
    public async Task<MessageState?> Message(string channel, string message, CancellationToken ct) { var c = await Channel(channel, ct); var m = await Call(() => c.GetMessageAsync(Id(message), options: Options(ct))); return m == null ? null : Project(m); }
    public async IAsyncEnumerable<MessageState> History(string channel, DateTimeOffset since, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var c = await Channel(channel, ct); ulong? before = null;
        while (true) {
            ct.ThrowIfCancellationRequested();
            var batch = before == null ? await c.GetMessagesAsync(100, options: Options(ct)).FlattenAsync() : await c.GetMessagesAsync(before.Value, Direction.Before, 100, options: Options(ct)).FlattenAsync();
            var messages = batch.OrderByDescending(m => m.Id).ToArray(); if (messages.Length == 0) yield break;
            foreach (var m in messages) { if (m.Timestamp < since) yield break; yield return Project(m); }
            before = messages[^1].Id;
        }
    }
    private static AllowedMentions Mentions(OutgoingMessage m) => new(m.MentionEveryone ? AllowedMentionTypes.Everyone : AllowedMentionTypes.None) { UserIds = m.MentionUsers.Select(Id).ToList(), RoleIds = m.MentionRoles.Select(Id).ToList(), MentionRepliedUser = false };
    public static Embed BuildEmbed(OutgoingMessage m)
    {
        if (m.Card != null && m.OrbatId == null) return m.Card.Build(m.Summary!, m.Title, m.Marker);
        var e = new EmbedBuilder().WithFooter(m.Marker);
        if (m.Image != null) e.WithImageUrl("attachment://" + m.ImageName);
        if (m.Title != null) e.WithTitle(m.Title.Length > 256 ? m.Title[..256] : m.Title);
        if (m.Summary != null && m.Summary.Length > 0) e.WithDescription(m.Summary.Length > 4000 ? m.Summary[..4000] : m.Summary);
        if (m.OrbatUrl != null) e.WithUrl(m.OrbatUrl);
        if (m.Schedule != null && m.Schedule.Length > 0) e.AddField("Schedule", m.Schedule);
        if (m.OrbatId != null) {
            var status = m.Signup ? "Signups open" : "Signups unavailable";
            e.AddField("Participation", status + (m.Availability ? " · Availability open" : " · Availability unavailable"));
        }
        return e.Build(); }
    private static MessageComponent Components(OutgoingMessage m)
    {
        var b = new ComponentBuilder();
        if (m.OrbatId is { } id) {
            b.WithButton("Sign up / Change slot", $"signup:{id}", ButtonStyle.Primary, disabled: !m.Signup);
            b.WithButton("Cancel signup", $"cancel:{id}", ButtonStyle.Secondary, disabled: !m.Signup);
            b.WithButton("Availability", $"availability:{id}", ButtonStyle.Secondary, disabled: !m.Availability);
            if (m.OrbatUrl != null) b.WithButton("Open ORBAT", style: ButtonStyle.Link, url: m.OrbatUrl);
        }
        return m.InteractionPrefix == null ? b.Build() : new InteractionScope(m.InteractionPrefix).Encode(b.Build());
    }
    public async Task<string> Send(string channel, OutgoingMessage message, CancellationToken ct)
    {
        var c = await Channel(channel, ct); await GuardThreadWrite(c, ct);
        var sent = message.Image == null ? await Call(() => c.SendMessageAsync(message.Content, embed: BuildEmbed(message), allowedMentions: Mentions(message), components: Components(message), options: Options(ct))) : await Call(async () => { using var stream = new MemoryStream(message.Image); return await c.SendFileAsync(stream, message.ImageName!, message.Content, embed: BuildEmbed(message), allowedMentions: Mentions(message), components: Components(message), options: Options(ct)); });
        return sent.Id.ToString();
    }
    public async Task Edit(string channel, string id, OutgoingMessage message, CancellationToken ct)
    {
        var c = await Channel(channel, ct); await GuardThreadWrite(c, ct);
        if (await c.GetMessageAsync(Id(id), options: Options(ct)) is not IUserMessage existing) throw new ActionFailure("message_missing");
        using var stream = message.Image == null ? null : new MemoryStream(message.Image);
        await Call(() => existing.ModifyAsync(p => { p.Content = message.Content; p.Embed = BuildEmbed(message); p.AllowedMentions = Mentions(message); p.Components = Components(message); if (stream != null) { p.Attachments = new[] { new FileAttachment(stream, message.ImageName!) }; } }, Options(ct)));
    }
    public async Task AddReactions(string channel, string id, string[] emoji, CancellationToken ct) { var c = await Channel(channel, ct); await GuardThreadWrite(c, ct); if (await c.GetMessageAsync(Id(id), options: Options(ct)) is not IUserMessage m) throw new ActionFailure("message_missing"); foreach (var e in emoji) await Call(() => m.AddReactionAsync(Emote.TryParse(e, out var emote) ? emote : new Emoji(e), Options(ct))); }
    public async Task Delete(string channel, string id, CancellationToken ct) { var c = await Channel(channel, ct); await Call(() => c.DeleteMessageAsync(Id(id), Options(ct))); }
    public async Task DirectMessage(string member, string content, MessageCard card, CancellationToken ct) { var user = await Call(() => client.GetUserAsync(Id(member), options: Options(ct)).AsTask()) ?? throw new ActionFailure("alert_user_missing"); await Call(() => user.SendMessageAsync(embed: card.Build(content), allowedMentions: AllowedMentions.None, options: Options(ct))); }
}
