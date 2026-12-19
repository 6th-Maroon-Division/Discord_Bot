using System.Text.Json;
namespace SixMd.Bot;
public sealed class Announcements(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config, Effects effects, MediaDownloader media, KeyedLocks locks)
{
    private static OutgoingMessage Build(int id, string text, string marker, string url, byte[] image, bool signup, bool availability, string mention = "none", JsonElement? operation = null)
    {
        var content = (mention == "everyone" ? "@everyone " : mention != "none" ? $"<@&{mention}> " : "") + text;
        return new(content, marker, [], mention is not "none" and not "everyone" ? [mention] : [], mention == "everyone", image, "roster.png", id, url, signup, availability, operation?.Text("name"), operation?.Text("description"), operation == null ? null : Schedule.Describe(operation.Value));
    }
    public async Task<Dictionary<string, string>> Command(DiscordClaimedCommand command, CancellationToken ct)
    {
        config.RequireFresh(); var s = config.Current!.Settings; if (!s.AnnouncementsEnabled) throw new ActionFailure("feature_disabled");
        var id = command.Payload.Number("orbatId"); using var held = await locks.Acquire("announcement:" + id, ct);
        var destination = command.Payload.Text("channelId"); var text = command.Payload.Text("missionText");
        var reference = await website.Get<JsonElement>($"discord/announcements/{id}", ct);
        var announcement = reference.GetProperty("announcement"); var existingId = announcement.Text("messageId");
        // Render endpoint explicitly forbids snapshots while commands are pending: use canonical public ORBAT data + live website image.
        var orbat = await website.Get<JsonElement>($"orbats/{id}/full", ct);
        var url = s.WebsiteUrl.TrimEnd('/') + "/orbats/" + id;
        var image = await media.Image(url + "/opengraph-image", s.WebsiteUrl, ct);
        var mention = command.Kind is "announcement.publish" or "announcement.reping" ? command.Payload.Text("mention", "none") : "none";
        if (mention == "everyone" && !s.AllowEveryoneMention || mention is not "none" and not "everyone" && !s.MentionRoleIds.Contains(mention)) throw new ActionFailure("mention_not_allowed");
        var cutoff = Schedule.Cutoff(orbat);
        var open = cutoff == null || cutoff >= DateTimeOffset.UtcNow;
        var message = Build(id, text, "command:" + command.Id, url, image, s.SignupEnabled && open, s.AvailabilityEnabled && open, mention, orbat);
        string messageId;
        if (command.Kind is "announcement.publish" or "announcement.repost") messageId = await effects.SendOnce("announcement-effect:" + command.Id, destination, message, ct);
        else {
            if (existingId.Length == 0) throw new ActionFailure("message_missing");
            var effectId = "announcement-effect:" + command.Id;
            var state = await store.Read(ct);
            if (command.Kind == "announcement.reping" && state.Work.TryGetValue(effectId, out var effect) && effect.Phase is "executing" or "uncertain") {
                var actual = await discord.Message(destination, existingId, ct);
                if (actual?.Marker != message.Marker) throw new ActionFailure("uncertain_reping", uncertain: true);
            } else if (!state.Work.TryGetValue(effectId, out var finished) || finished.Phase != "done") {
                await store.Put(new(effectId, "announcement.effect", command.Payload, "executing"), ct);
                await discord.Edit(destination, existingId, message, ct);
            }
            messageId = existingId;
            await store.Put(new(effectId, "announcement.effect", command.Payload, "done"), ct);
        }
        return new() { ["channelId"] = destination, ["messageId"] = messageId };
    }
    public async Task Reconcile(CancellationToken ct)
    {
        config.RequireFresh(); var s = config.Current!.Settings; if (!s.AnnouncementsEnabled) return;
        var announcements = await website.All<DiscordAnnouncementReference>("discord/announcements", ct);
        foreach (var reference in announcements.Where(r => !string.IsNullOrEmpty(r.MessageId))) {
            using var held = await locks.Acquire("announcement:" + reference.OrbatId, ct);
            for (var repair = 0; repair < 6; repair++) {
            var edited = false;
            try {
                var snapshot = await website.Get<JsonElement>($"discord/announcements/{reference.OrbatId}/render", ct);
                if (!snapshot.Flag("needsUpdate") || snapshot.Text("missingAt").Length > 0) break;
                var channel = snapshot.Text("channelId"); var id = snapshot.Text("messageId"); var revision = snapshot.Text("contentRevision");
                var content = snapshot.GetProperty("content"); var controls = content.GetProperty("controls");
                string outcome;
                if (await discord.Message(channel, id, ct) == null) outcome = "missing";
                else {
                    var image = await media.Image(snapshot.Text("imageUrl"), s.WebsiteUrl, ct);
                    config.RequireFresh();
                    await discord.Edit(channel, id, Build(reference.OrbatId, content.Text("missionText"), "render:" + revision, content.Text("orbatUrl"), image, controls.Flag("signup"), controls.Flag("availability"), operation: content.GetProperty("orbat")), ct);
                    outcome = "updated"; edited = true;
                }
                // Always post the actual receipt; stale 409 forces next sweep to fetch/repair, even after a previously matching receipt.
                await website.Post<JsonElement>($"discord/announcements/{reference.OrbatId}/render", new { channelId = channel, messageId = id, contentRevision = revision, outcome }, ct);
                break;
            } catch (ApiFailure e) when (e.Status is 409 or 404) {
                if (e.Status == 409 && edited) continue; // stale edit must refetch and repair now
                break; // pending explicit command, removed operation, or changed target
            }
            }
        }
    }
    public async Task<Dictionary<string, string>> PublishMenu(DiscordClaimedCommand command, CancellationToken ct)
    {
        config.RequireFresh(); var menu = ConfigurationManager.Menus(config.Current!.Settings).FirstOrDefault(m => m.Id == command.Payload.Text("menuId")) ?? throw new ActionFailure("menu_missing");
        var mappings = await website.All<JsonElement>($"ranks/discord-roles?guildId={config.Current.Settings.GuildId}&activeOnly=true", ct);
        if (menu.Entries.Any(e => mappings.Any(m => m.Text("discordRoleId") == e.RoleId))) throw new ActionFailure("protected_menu_role");
        var text = "**" + menu.Title + "**\n" + menu.Description + "\n" + string.Join('\n', menu.Entries.Select(e => e.Emoji + " " + e.Label));
        var outgoing = MessageCard.From(config.Current.Settings).Post(text, "menu-command:" + command.Id);
        var references = await website.All<JsonElement>("discord/menu-messages", ct);
        var reference = references.FirstOrDefault(r => r.Text("menuId") == menu.Id && r.Text("channelId") == menu.ChannelId);
        var messageId = reference.ValueKind == JsonValueKind.Undefined ? "" : reference.Text("messageId");
        if (messageId.Length == 0 || await discord.Message(menu.ChannelId, messageId, ct) == null) messageId = await effects.SendOnce("menu-effect:" + command.Id, menu.ChannelId, outgoing, ct);
        else await discord.Edit(menu.ChannelId, messageId, outgoing, ct);
        await discord.AddReactions(menu.ChannelId, messageId, menu.Entries.Select(e => e.Emoji).ToArray(), ct);
        return new() { ["messageId"] = messageId, ["channelId"] = menu.ChannelId };
    }
}
