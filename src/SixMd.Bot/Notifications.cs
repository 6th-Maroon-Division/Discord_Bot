using System.Globalization;
using System.Text.Json;

namespace SixMd.Bot;

public sealed class Notifications(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config)
{
    public static bool Enabled(JsonElement preferences, string type, string method) =>
        type is "orbatAnnouncements" or "trainingScheduled" or "trainingUpdated" or "trainingCancelled" or "trainingReminders" or "promotionAnnouncements"
        && method is "dmEnabled" or "channelMentionsEnabled" && preferences.Flag(type) && preferences.Flag(method);

    private string Site => config.Current!.Settings.WebsiteUrl.TrimEnd('/');
    private static string Label(string text) => Discord.Format.Sanitize(text.ReplaceLineEndings(" ").Trim());

    public async Task<bool> Orbat(JournalEntry entry, CancellationToken ct)
    {
        config.RequireFresh();
        var id = entry.Payload.Number("orbatId");
        var command = (await store.Read(ct)).Work.GetValueOrDefault("command:" + entry.Payload.Number("commandId"));
        if (command?.Phase is "failed" or "superseded" || id <= 0) return true;
        if (command?.Phase != "done") return false;
        var title = command.Payload.Text("kind") == "announcement.reping" ? "ORBAT reminder" : "ORBAT published";
        var message = $"**{title} · #{id}**\n[View the roster and sign up]({Site}/orbats/{id})";
        foreach (var member in await website.All<DiscordMember>("discord/members", ct))
            await Deliver(entry.Id, member, "orbatAnnouncements", message, entry.Payload.Text("channelId"), null, ct);
        return true;
    }

    public async Task Promotion(string eventId, DomainEvent ev, DiscordMember member, CancellationToken ct)
    {
        if (ev.Type != "user.rank_changed" || ev.Payload.Text("changeType") != "promotion"
            || ev.Payload.Number("userId") != member.UserId || ev.Payload.Text("discordUserId") != member.DiscordId
            || member.UserRank is not { ValueKind: JsonValueKind.Object } ranks
            || !ranks.TryGetProperty("currentRank", out var rank) || rank.ValueKind != JsonValueKind.Object
            || rank.Number("id") <= 0 || rank.Number("id") != ev.Payload.Number("newRankId")) return;
        config.RequireFresh();
        var message = $"**Promotion confirmed**\nCongratulations! You’ve been promoted to **{Label(rank.Text("name"))}**.\n[View your profile]({Site}/profile)";
        await Deliver(eventId, member, "promotionAnnouncements", message, config.Current!.Settings.PromotionNotificationChannelId, null, ct);
    }

    private static DateTimeOffset? Timestamp(JsonElement source, string key) =>
        DateTimeOffset.TryParse(source.Text(key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    public async Task Training(DomainEvent ev, TimeProvider clock, CancellationToken ct)
    {
        var (type, headline) = ev.Type switch {
            "training.scheduled" => ("trainingScheduled", "Training scheduled"),
            "training.updated" => ("trainingUpdated", "Training updated"),
            "training.cancelled" => ("trainingCancelled", "Training cancelled"),
            "training.reminder_due" => ("trainingReminders", "Training reminder"),
            _ => (null, null)
        };
        var id = ev.Payload.Number("sessionId");
        if (type == null || id <= 0) return;
        config.RequireFresh();
        JsonElement session;
        try { session = await website.Get<JsonElement>($"training-sessions/{id}", ct); }
        catch (ApiFailure e) when (e.Status == 404) { return; }
        if (session.Number("id") != id) return;
        var status = session.Text("status");
        var start = Timestamp(session, "startsAt");
        var cancelled = type == "trainingCancelled";
        var reminder = type == "trainingReminders";
        var version = Timestamp(session, "updatedAt");
        var validStatus = type switch {
            "trainingCancelled" => status == "cancelled",
            "trainingUpdated" => status is "scheduled" or "in_progress",
            _ => status == "scheduled"
        };
        if (!validStatus) return;
        if (reminder) {
            var now = clock.GetUtcNow();
            if (start == null || start <= now || start > now.AddDays(1) || start != Timestamp(ev.Payload, "startsAt")) return;
        } else if (version == null || version != Timestamp(ev.Payload, "version")) return;

        // A new attendee can trigger another reminder event for the same start time.
        var key = reminder ? $"training:{id}:reminder:{start!.Value.ToUnixTimeMilliseconds()}"
            : $"training:{id}:{type}:{version!.Value.ToUnixTimeMilliseconds()}";
        var title = Label(session.GetProperty("training").Text("name"));
        var message = $"**{headline} · {title}**";
        if (!cancelled && start is { } time) {
            var seconds = time.ToUnixTimeSeconds();
            message += $"\n<t:{seconds}:F> (<t:{seconds}:R>)";
            if (session.TryGetProperty("durationMinutes", out var duration) && duration.ValueKind == JsonValueKind.Number)
                message += $" · {duration.GetInt32()} min";
        }
        // Older versions journaled training deliveries under the feed event ID.
        var legacyPrefix = $"notification:event:training:{ev.Id}:";
        var prior = (await store.Read(ct)).Work;
        var linked = (await website.All<DiscordMember>("discord/members", ct)).ToLookup(m => m.UserId);
        // A cancellation snapshot preserves request identities after the website clears links.
        // Legacy events without a snapshot cannot establish the exact recipient set.
        var recipients = cancelled ? ev.Payload.Items("recipients") : session.Items("attendees");
        foreach (var attendee in recipients) {
            if (!cancelled && attendee.Text("status") is not ("scheduled" or "attended")) continue;
            if (reminder && ev.Payload.Number("reminderRosterId") is > 0 and var last && attendee.Number("id") > last) continue;
            var member = linked[attendee.Number("userId")].FirstOrDefault();
            if (member == null || prior.ContainsKey($"{legacyPrefix}{member.DiscordId}:dmEnabled")) continue;
            int? request = attendee.TryGetProperty("trainingRequestId", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
            var link = request != null ? $"[Open training request]({Site}/trainings/requests/{request})" : $"[View my training]({Site}/profile?tab=trainings)";
            await Deliver(key, member, type, message + "\n" + link, config.Current!.Settings.TrainingNotificationChannelId, request, ct);
        }
    }

    public async Task Deliver(string eventId, DiscordMember member, string type, string message, string? channelId, int? trainingRequestId, CancellationToken ct)
    {
        config.RequireFresh();
        JsonElement preferences;
        try {
            preferences = await website.Get<JsonElement>($"users/{member.UserId}/notification-preferences", ct);
            if (!Enabled(preferences, type, "dmEnabled") &&
                (string.IsNullOrEmpty(channelId) || !Enabled(preferences, type, "channelMentionsEnabled"))) return;
            if (trainingRequestId is { } request) {
                var subscription = await website.Get<JsonElement>($"training-requests/{request}/subscriptions/{member.UserId}", ct);
                if (!subscription.Flag("discordEnabled")) return;
            }
        } catch (ApiFailure e) when (e.Status is 403 or 404) { return; }

        foreach (var method in new[] { "dmEnabled", "channelMentionsEnabled" }) {
            if (!Enabled(preferences, type, method)) continue;
            if (method == "channelMentionsEnabled" && string.IsNullOrEmpty(channelId)) continue;
            var key = $"notification:{eventId}:{member.DiscordId}:{method}";
            var prior = (await store.Read(ct)).Work.GetValueOrDefault(key);
            if (prior != null && prior.Phase != "retry") continue;
            config.RequireFresh();
            var effect = new JournalEntry(key, "notification.effect", Wire.Element(new { member = member.DiscordId, type, method }),
                "executing", (prior?.Attempts ?? 0) + 1);
            await store.Put(effect, ct);
            try {
                var style = MessageCard.From(config.Current!.Settings);
                if (method == "dmEnabled") await discord.DirectMessage(member.DiscordId, message, style, ct);
                else await discord.Send(channelId!, style.Post(message, key, [member.DiscordId]) with { Content = $"<@{member.DiscordId}>" }, ct);
            } catch (ActionFailure e) {
                var retry = e.Retryable && !e.Uncertain && effect.Attempts < 6;
                await store.Put(effect with { Phase = retry ? "retry" : "failed", ErrorCode = e.Uncertain ? "delivery_uncertain" : e.Code }, CancellationToken.None);
                if (retry) throw;
                continue;
            }
            await store.Put(effect with { Phase = "done" }, ct);
        }
    }
}
