using Discord;
using System.Text.Json;

namespace SixMd.Bot;

public sealed record SignupView(string Text, MessageComponent? Controls = null);

public sealed class SignupFlow(MemberInteractions members)
{
    private const int SquadsPerPage = 25;
    private const int SlotsPerPage = 10;

    private static string Short(string value, int limit)
    {
        value = value.ReplaceLineEndings(" ").Trim();
        if (value.Length <= limit) return value;
        var cut = limit - 1;
        if (char.IsHighSurrogate(value[cut - 1])) cut--;
        return value[..cut] + "…";
    }

    private static string Name(JsonElement slot) => Short(slot.Text("squadName"), 80) + " · " + Short(slot.Text("slotName"), 80);
    private static string Reason(JsonElement slot) => slot.Items("reasons").FirstOrDefault() is { ValueKind: JsonValueKind.Object } reason
        ? reason.Text("message", "Unavailable") : "Unavailable";

    public async Task<SignupView> Handle(string interaction, string author, int orbat, string[] parts, string? selected, CancellationToken ct)
    {
        if (parts[0] == "keep") return new("No changes made.");
        var slots = await members.Eligibility(author, orbat, ct);
        if (slots.Count == 0) return new("No slots are listed for this operation.");
        var current = slots[0].GetProperty("currentSignup");
        var signed = current.ValueKind == JsonValueKind.Object;
        int signupId = signed ? current.Number("id") : 0, currentId = signed ? current.Number("slotId") : 0;
        var own = slots.FirstOrDefault(s => s.Number("slotId") == currentId);
        var currentName = own.ValueKind == JsonValueKind.Object ? Name(own) : "your current slot";
        var heading = signed ? $"**Your slot** · {currentName}" : "You haven’t signed up yet.";
        var controls = new ComponentBuilder();
        SignupView Refresh(string text) => new(text, controls.WithButton("View squads", $"signup:{orbat}").Build());
        int Arg(int index) => int.TryParse(parts.ElementAtOrDefault(index), out var value) ? value : 0;

        if (parts[0] is "cancel" or "cancel-confirm") {
            if (!signed) return Refresh("You have no signup to cancel.");
            if (parts[0] == "cancel")
                return new($"Cancel your signup for **{currentName}**?", controls
                    .WithButton("Keep signup", $"keep:{orbat}", ButtonStyle.Secondary)
                    .WithButton("Confirm cancellation", $"cancel-confirm:{orbat}:{signupId}:{currentId}", ButtonStyle.Danger).Build());
            if (Arg(2) != signupId || Arg(3) != currentId) return Refresh("Your signup changed. Nothing was cancelled.");
            await members.Mutate(interaction, author, orbat, "signup", HttpMethod.Delete, new { signupId }, ct);
            return Refresh($"Cancelled your signup for **{currentName}**.");
        }

        if (parts[0] == "slot") {
            var target = slots.FirstOrDefault(s => s.Number("slotId") == Arg(2));
            if (target.ValueKind == JsonValueKind.Undefined) return Refresh("That slot is no longer listed.");
            if (parts.Length != 5 || Arg(3) != signupId || Arg(4) != currentId)
                return Refresh("Your signup or this menu changed. Choose a slot again.");
            if (Arg(2) == currentId) return Refresh(heading);
            if (!target.Flag("allowed")) return Refresh($"{Name(target)} · {Short(Reason(target), 500)}");
            var slotId = target.Number("slotId");
            object body = signed ? new { signupId, slotId } : new { slotId };
            await members.Mutate(interaction, author, orbat, "signup", signed ? HttpMethod.Patch : HttpMethod.Post, body, ct);
            return Refresh(signed ? $"Moved from {currentName} to **{Name(target)}**." : $"Signed up for **{Name(target)}**.");
        }

        var squads = slots.GroupBy(s => s.Number("squadId")).ToArray();
        if (parts[0] == "signup") {
            var last = (squads.Length - 1) / SquadsPerPage;
            var page = Math.Clamp(Arg(2), 0, last);
            var menu = new SelectMenuBuilder().WithCustomId($"squad:{orbat}").WithPlaceholder("Choose a squad");
            foreach (var group in squads.Skip(page * SquadsPerPage).Take(SquadsPerPage)) {
                var count = group.Count(s => s.Flag("allowed") && s.Number("slotId") != currentId);
                var description = count == 1 ? "1 role available" : $"{count} roles available";
                if (group.Any(s => s.Number("slotId") == currentId)) description += " · Your squad";
                menu.AddOption(Short(group.First().Text("squadName"), 100), group.Key.ToString(), description);
            }
            controls.WithSelectMenu(menu);
            if (page > 0) controls.WithButton("Previous", $"signup:{orbat}:{page - 1}", row: 1);
            if (page < last) controls.WithButton("Next", $"signup:{orbat}:{page + 1}", row: 1);
            return new($"{heading}\n**Squads** · {page + 1}/{last + 1}\nChoose a squad to see roles and requirements.", controls.Build());
        }

        var squad = parts[0] == "squad" ? (int.TryParse(selected, out var id) ? id : 0) : Arg(2);
        var index = Array.FindIndex(squads, g => g.Key == squad);
        if (index < 0) return Refresh("That squad is no longer listed.");
        var roles = squads[index].ToArray();
        var lastPage = (roles.Length - 1) / SlotsPerPage;
        var slotPage = Math.Clamp(Arg(3), 0, lastPage);
        var lines = new List<string> { heading, $"**{Short(roles[0].Text("squadName"), 80)}** · {slotPage + 1}/{lastPage + 1}",
            signed ? "Choose a role to move your signup." : "Choose a role to sign up." };
        var n = 0;
        foreach (var slot in roles.Skip(slotPage * SlotsPerPage).Take(SlotsPerPage)) {
            var slotId = slot.Number("slotId");
            var label = Short(slot.Text("slotName"), 55);
            var taken = slot.Number("signupCount");
            var occupancy = slot.TryGetProperty("capacity", out var capacity) && capacity.ValueKind == JsonValueKind.Number
                ? $"{taken}/{capacity.GetInt32()}" : $"{taken} joined";
            var mine = slotId == currentId;
            var allowed = slot.Flag("allowed");
            var detail = mine ? "Your slot" : !allowed ? Short(Reason(slot), 70) : slot.Flag("temporary") ? "Temporary access" : "Available";
            lines.Add($"{++n}. {label} · {occupancy} · {detail}");
            controls.WithButton($"{n}. {label}", $"slot:{orbat}:{slotId}:{signupId}:{currentId}",
                mine ? ButtonStyle.Success : allowed ? ButtonStyle.Primary : ButtonStyle.Secondary,
                disabled: mine || !allowed, row: (n - 1) / 5);
        }
        controls.WithButton("Back to squads", $"signup:{orbat}:{index / SquadsPerPage}", ButtonStyle.Secondary, row: 2);
        if (slotPage > 0) controls.WithButton("Previous", $"slots-page:{orbat}:{squad}:{slotPage - 1}", row: 2);
        if (slotPage < lastPage) controls.WithButton("Next", $"slots-page:{orbat}:{squad}:{slotPage + 1}", row: 2);
        return new(string.Join('\n', lines), controls.Build());
    }
}
