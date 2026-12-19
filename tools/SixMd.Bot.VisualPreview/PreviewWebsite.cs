using SixMd.Bot;
using System.Text.Json;

namespace SixMd.Bot.VisualPreview;

// Only the explicitly created local roster crosses this boundary. Domain mutations
// below are synthetic; no real user, moderation, command or preference is changed.
public sealed class PreviewWebsite(IWebsite local, DiscordConfig snapshot, string recipient) : IWebsite
{
    public DiscordConfig Snapshot { get; set; } = snapshot;
    public int OrbatId { get; set; }
    public string Scenario { get; set; } = "empty";
    public JsonElement Note { get; set; } = Wire.Element(null!);
    public int? CurrentSlot { get; set; }
    public int SignupId { get; set; } = 501;
    public int? FailNextRead { get; set; }
    public string ExistingMessage { get; set; } = "";
    public string AnnouncementChannel { get; set; } = "";
    public string TrainingStatus { get; set; } = "scheduled";
    public DateTimeOffset Stamp { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset StartsAt { get; } = DateTimeOffset.UtcNow.AddHours(3);
    public DiscordMember Member => new() { Id = 1, UserId = 2, DiscordId = recipient, Username = "Preview Recruit", NameRevision = 1,
        UserRank = Wire.Element(new { currentRank = new { id = 2, name = "Corporal", abbreviation = "Cpl" }, retired = false }) };
    public List<(string Method, string Path)> EmulatedCalls { get; } = [];

    public JsonElement[] Slots() => Scenario == "no-slots" ? [] : Enumerable.Range(0, 37).Select(i => {
        var squad = i < 12 ? 1 : i - 10;
        var names = new[] { "Section commander", "Rifleman", "Medic", "Automatic rifleman", "Grenadier", "Combat engineer", "Marksman", "Radio operator", "Assistant gunner", "Anti-tank specialist", "Driver", "Crew commander" };
        var slot = 1001 + i;
        var full = i == 0; var restricted = i is 2 or 3;
        var reason = full ? "This slot is full." : i == 2 ? "The required rank has not been met." : "Required training has not been completed.";
        return Wire.Element(new { slotId = slot, squadId = squad, squadName = squad == 1 ? "Alpha — Rifle section" : $"Support squad {squad:00}",
            slotName = names[i % names.Length], signupCount = full || CurrentSlot == slot || i == 1 ? 1 : 0, capacity = full ? 1 : 2,
            allowed = !full && !restricted, temporary = i == 4,
            reasons = full || restricted ? new[] { new { code = full ? "slot_full" : "requirement_missing", message = reason } } : [],
            currentSignup = CurrentSlot is { } own ? (object)new { id = SignupId, slotId = own } : null });
    }).ToArray();

    public async Task<ApiPage<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? idempotencyKey = null)
    {
        ct.ThrowIfCancellationRequested();
        var clean = path.Split('?')[0];
        if (clean == $"orbats/{OrbatId}/full" && method == HttpMethod.Get) return await local.Send<T>(method, path, body, ct, idempotencyKey);
        EmulatedCalls.Add((method.Method, clean));
        object? data;
        var input = Wire.Element(body ?? new { });
        if (clean == "discord/config") data = Snapshot;
        else if (clean.StartsWith("ranks/discord-roles")) data = Array.Empty<object>();
        else if (clean == "discord/members") data = new[] { Member };
        else if (clean.StartsWith("users/") && clean.EndsWith("/notification-preferences")) data = new {
            orbatAnnouncements = true, trainingScheduled = true, trainingUpdated = true, trainingCancelled = true, trainingReminders = true, promotionAnnouncements = true, dmEnabled = true, channelMentionsEnabled = true };
        else if (clean.StartsWith("training-requests/") && clean.Contains("/subscriptions/")) data = new { discordEnabled = true, websiteEnabled = true };
        else if (clean.StartsWith("training-sessions/")) data = new { id = 7, status = TrainingStatus, updatedAt = Stamp, startsAt = StartsAt, durationMinutes = 90,
            training = new { name = "Navigation and radio procedure — visual test" }, attendees = new[] { new { id = 1, userId = 2, status = "scheduled", trainingRequestId = (int?)2147483000 } } };
        else if (clean.StartsWith("discord/members/") && clean.EndsWith("/eligibility")) {
            if (FailNextRead is { } status) { FailNextRead = null; throw new ApiFailure(status, status == 404 ? "not_found" : "conflict", null); }
            data = Slots();
        } else if (clean.StartsWith("discord/members/") && clean.EndsWith("/availability")) {
            if (method == HttpMethod.Patch) Note = Wire.Element(new { status = input.Text("status"), reason = input.Text("reason"), lateMinutes = AvailabilityNote.Estimate(input, "lateMinutes"), leaveEarlyMinutes = AvailabilityNote.Estimate(input, "leaveEarlyMinutes") });
            else if (method == HttpMethod.Delete) Note = Wire.Element(null!);
            data = Note;
        } else if (clean.StartsWith("discord/members/") && clean.EndsWith("/signup")) {
            CurrentSlot = method == HttpMethod.Delete ? null : input.Number("slotId");
            data = method == HttpMethod.Delete ? null : new { id = SignupId, slotId = CurrentSlot, orbatId = OrbatId, userId = 2, createdAt = Stamp };
        } else if (clean == $"discord/announcements/{OrbatId}") data = new { announcement = new { messageId = ExistingMessage, channelId = AnnouncementChannel } };
        else if (clean == "discord/menu-messages") data = Array.Empty<object>();
        else if (clean == "discord/announcements") data = Array.Empty<object>();
        else if (clean == "discord/operations") data = new { id = 1 };
        else throw new InvalidOperationException("Preview API route is not allowlisted.");
        return new(Wire.Element(data!).Deserialize<T>(Wire.Json)!, new());
    }
}
