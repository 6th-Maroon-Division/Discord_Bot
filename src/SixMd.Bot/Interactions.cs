using Discord;
using Discord.WebSocket;
using System.Text.Json;
namespace SixMd.Bot;
public sealed record AvailabilityNote(string Status, string Reason, int? LateMinutes, int? LeaveEarlyMinutes)
{
    public static string Label(string status) => status switch {
        "absent" => "Absent", "unsure" => "Unsure", "late_unsure" => "Arriving late or leaving early",
        _ => throw new ActionFailure("invalid_status")
    };

    public static AvailabilityNote Parse(string status, string reason, string? late, string? early)
    {
        Label(status);
        static int? Minutes(string? value) => string.IsNullOrWhiteSpace(value) ? null :
            int.TryParse(value, out var n) && n >= 0 ? n : throw new ActionFailure("invalid_minutes");
        var note = new AvailabilityNote(status, reason.Trim(), Minutes(late), Minutes(early));
        if ((status == "late_unsure") != (note.LateMinutes.HasValue || note.LeaveEarlyMinutes.HasValue))
            throw new ActionFailure("timing_required");
        return note;
    }

    public static int? Estimate(JsonElement note, string key) =>
        note.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetInt32() : null;

    public static string Describe(JsonElement note)
    {
        if (note.ValueKind == JsonValueKind.Null) return "No availability note.";
        var lines = new List<string> { Label(note.Text("status")) };
        if (Estimate(note, "lateMinutes") is int late) lines.Add($"Arriving {late} min late");
        if (Estimate(note, "leaveEarlyMinutes") is int early) lines.Add($"Leaving {early} min early");
        if (note.Text("reason") is { Length: > 0 } reason) lines.Add(reason);
        return string.Join('\n', lines);
    }
}

public sealed class MemberInteractions(IWebsite website, StateStore store, ConfigurationManager config)
{
    public Task<List<JsonElement>> Eligibility(string author, int orbat, CancellationToken ct) => website.All<JsonElement>($"discord/members/{author}/orbats/{orbat}/eligibility", ct);
    public Task<JsonElement> Availability(string author, int orbat, CancellationToken ct) => website.Get<JsonElement>($"discord/members/{author}/orbats/{orbat}/availability", ct);
    public async Task<JsonElement> Mutate(string interactionId, string author, int orbat, string resource, HttpMethod method, object body, CancellationToken ct)
    {
        config.RequireFresh();
        var key = "interaction:" + interactionId;
        var path = $"discord/members/{author}/orbats/{orbat}/{resource}";
        var bodyHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body, Wire.Json)));
        var request = Wire.Element(new { path, method = method.Method, bodyHash });
        var state = await store.Read(ct);
        if (state.Work.TryGetValue(key, out var prior)) {
            if (prior.Payload.GetRawText() != request.GetRawText()) throw new ActionFailure("interaction_mismatch");
            if (prior.Phase == "done") return prior.Result!.Value;
            if (resource == "availability" && prior.Phase is "executing" or "uncertain") {
                // Availability does not implement server receipts. Reconcile instead of overwriting a newer note.
                var current = await website.Get<JsonElement>(path, ct);
                var desired = Wire.Element(body);
                var matches = method == HttpMethod.Delete ? current.ValueKind == JsonValueKind.Null : current.ValueKind == JsonValueKind.Object && current.Text("status") == desired.Text("status") && current.Text("reason").Trim() == desired.Text("reason").Trim() && (desired.Text("status") != "late_unsure" || AvailabilityNote.Estimate(current, "lateMinutes") == AvailabilityNote.Estimate(desired, "lateMinutes") && AvailabilityNote.Estimate(current, "leaveEarlyMinutes") == AvailabilityNote.Estimate(desired, "leaveEarlyMinutes"));
                if (!matches) throw new ActionFailure("uncertain_availability", uncertain: true);
                await store.Put(prior with { Phase = "done", Result = ReceiptData(resource, current) }, ct); return current;
            }
        }
        // This receipt supports duplicate delivery only; runtime never queues offline interactions for later submission.
        await store.Put(new(key, "interaction.receipt", request, "executing"), ct);
        try {
            var result = await website.Send<JsonElement>(method, path, body, ct, "discord-" + interactionId);
            await store.Put(new(key, "interaction.receipt", request, "done", Result: ReceiptData(resource, result.Data)), ct); return result.Data;
        } catch { await store.Put(new(key, "interaction.receipt", request, "uncertain"), CancellationToken.None); throw; }
    }
    private static JsonElement ReceiptData(string resource, JsonElement result) => resource == "availability" && result.ValueKind == JsonValueKind.Object ? Wire.Element(new { status = result.Text("status"), lateMinutes = AvailabilityNote.Estimate(result, "lateMinutes"), leaveEarlyMinutes = AvailabilityNote.Estimate(result, "leaveEarlyMinutes") }) : result;
}
public sealed class InteractionUi(MemberInteractions members, ConfigurationManager config, InteractionScope? scope = null)
{
    public Embed Card(string text) => MessageCard.From(config.Current?.Settings).Build(text);

    public async Task Component(SocketMessageComponent interaction, CancellationToken ct)
    {
        var customId = scope == null ? interaction.Data.CustomId : scope.Decode(interaction.Data.CustomId);
        if (customId == null) return;
        var parts = customId.Split(':');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var orbat) || orbat <= 0) return;
        var author = interaction.User.Id.ToString();
        if (parts is ["availability-edit", _, "absent" or "unsure" or "late_unsure"]) {
            var status = parts[2];
            var modal = new ModalBuilder().WithTitle(AvailabilityNote.Label(status)).WithCustomId(scope?.Encode($"availability-save:{orbat}:{status}") ?? $"availability-save:{orbat}:{status}");
            if (status == "late_unsure") {
                modal.AddTextInput("Arriving late (minutes)", "late", required: false, maxLength: 10)
                    .AddTextInput("Leaving early (minutes)", "early", required: false, maxLength: 10);
            }
            modal.AddTextInput("Optional reason", "reason", TextInputStyle.Paragraph, required: false, maxLength: 500);
            await interaction.RespondWithModalAsync(modal.Build()); return;
        }
        if (parts[0] is "signup" or "squad" or "slots-page" or "slot" or "cancel" or "cancel-confirm" or "keep") {
            // Only edit an existing picker when Discord identifies it as private.
            if (interaction.Message.Flags?.HasFlag(MessageFlags.Ephemeral) == true) await interaction.DeferAsync();
            else await interaction.DeferLoadingAsync(ephemeral: true);
            SignupView view;
            try {
                config.RequireFresh();
                view = await new SignupFlow(members).Handle(interaction.Id.ToString(), author, orbat, parts, interaction.Data.Values?.FirstOrDefault(), ct);
            } catch (ApiFailure e) { view = new(Error(e)); }
            catch (ActionFailure e) { view = new("Action unavailable: " + e.Code); }
            await interaction.ModifyOriginalResponseAsync(message => {
                message.Content = "";
                message.Embed = Card(view.Text);
                message.Components = scope?.Encode(view.Controls ?? new ComponentBuilder().Build()) ?? view.Controls ?? new ComponentBuilder().Build();
                message.AllowedMentions = AllowedMentions.None;
            });
            return;
        }
        await interaction.DeferAsync(ephemeral: true);
        try {
            config.RequireFresh();
            switch (parts[0]) {
                case "availability-edit": // Previously issued Edit buttons
                case "availability":
                    var note = await members.Availability(author, orbat, ct);
                    var buttons = new ComponentBuilder()
                        .WithButton("Absent", $"availability-edit:{orbat}:absent")
                        .WithButton("Unsure", $"availability-edit:{orbat}:unsure")
                        .WithButton("Late or leaving early", $"availability-edit:{orbat}:late_unsure");
                    if (note.ValueKind != JsonValueKind.Null)
                        buttons.WithButton("Clear", $"availability-clear:{orbat}", ButtonStyle.Danger);
                    await interaction.FollowupAsync(embed: Card(AvailabilityNote.Describe(note) +
                        "\n\nChoose a status to replace the whole note. For late arrival or early departure, enter at least one estimate in minutes."),
                        ephemeral: true, components: scope?.Encode(buttons.Build()) ?? buttons.Build(), allowedMentions: AllowedMentions.None); break;
                case "availability-clear":
                    await members.Mutate(interaction.Id.ToString(), author, orbat, "availability", HttpMethod.Delete, new { }, ct);
                    await interaction.FollowupAsync(embed: Card("Availability cleared."), ephemeral: true); break;
            }
        } catch (ApiFailure e) { await interaction.FollowupAsync(embed: Card(Error(e)), ephemeral: true, allowedMentions: AllowedMentions.None); }
        catch (ActionFailure e) { await interaction.FollowupAsync(embed: Card("Action unavailable: " + e.Code), ephemeral: true, allowedMentions: AllowedMentions.None); }
    }
    public async Task Modal(SocketModal modal, CancellationToken ct)
    {
        var customId = scope == null ? modal.Data.CustomId : scope.Decode(modal.Data.CustomId);
        if (customId == null) return;
        var parts = customId.Split(':');
        if (parts is not ["availability-save", _, var status] || !int.TryParse(parts[1], out var orbat) || orbat <= 0) {
            if (parts[0] == "availability-save") await modal.RespondAsync(embed: Card("Reopen Availability and choose a status."), ephemeral: true);
            return;
        }
        await modal.DeferAsync(ephemeral: true);
        try {
            var fields = modal.Data.Components.ToDictionary(x => x.CustomId, x => x.Value);
            var note = AvailabilityNote.Parse(status, fields.GetValueOrDefault("reason") ?? "", fields.GetValueOrDefault("late"), fields.GetValueOrDefault("early"));
            await members.Mutate(modal.Id.ToString(), modal.User.Id.ToString(), orbat, "availability", HttpMethod.Patch, note, ct);
            await modal.FollowupAsync(embed: Card($"Availability saved — {AvailabilityNote.Label(status)}."), ephemeral: true);
        } catch (ApiFailure e) { await modal.FollowupAsync(embed: Card(Error(e)), ephemeral: true, allowedMentions: AllowedMentions.None); }
        catch (ActionFailure e) {
            var message = e.Code switch {
                "invalid_minutes" => "Use whole minutes from 0 to 2147483647. Reopen Availability to try again.",
                "timing_required" => "Enter at least one estimate for late arrival or early departure. Reopen Availability to try again.",
                _ => "Action unavailable: " + e.Code
            };
            await modal.FollowupAsync(embed: Card(message), ephemeral: true);
        }
    }
    public string Error(ApiFailure e) => e.Status == 404 ? "Link your Discord account at " + config.Current?.Settings.WebsiteUrl + " and reopen this flow. The resource may also have been removed." : e.Status == 409 ? "The operation changed or is unavailable. Reopen this flow to fetch current eligibility." : e.Retryable ? "Website unavailable. Nothing is queued for later submission. Reopen the flow after recovery." : "Request rejected: " + e.Code;
}
