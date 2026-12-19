using Discord;
using Discord.WebSocket;
using System.Text.Json;

namespace SixMd.Bot.VisualPreview;

// Explicitly opt in to restyling an older gallery with its own welcome-test artwork.
public sealed class PreviewCards(DiscordSocketClient client, string run, string folder)
{
    private readonly JsonElement[] deliveries = JsonSerializer.Deserialize<JsonElement[]>(
        JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json"))).RootElement.GetProperty("deliveries"))!;

    private string Label(string kind) => $"**[VISUAL TEST · {run} · {kind}]**";

    private async Task<IUserMessage> Read(JsonElement delivery)
    {
        var channel = await client.Rest.GetChannelAsync(ulong.Parse(delivery.Text("route"))) as IMessageChannel;
        if (channel == null || await channel.GetMessageAsync(ulong.Parse(delivery.Text("messageId"))) is not IUserMessage msg
            || msg.Author.Id != client.CurrentUser.Id || msg.Content.Split('\n')[0] != Label(delivery.Text("kind")))
            throw new ActionFailure("preview_card_mismatch");
        return msg;
    }

    public async Task<DiscordSettings> Artwork(DiscordSettings settings)
    {
        var source = await Read(deliveries.Single(d => d.Text("kind") == "welcome_test"));
        var embed = source.Embeds.Single();
        string Image(string? url) => url?.StartsWith("https://cdn.discordapp.com/attachments/", StringComparison.Ordinal) == true
            ? url : throw new ActionFailure("preview_artwork_missing");
        return settings with { WelcomeThumbnailUrl = Image(embed.Thumbnail?.Url), WelcomeBannerUrl = Image(embed.Image?.Url) };
    }

    public async Task Refresh(DiscordSettings settings, string recipient, CancellationToken ct)
    {
        var style = MessageCard.From(settings);
        int updated = 0;
        async Task Update(IUserMessage msg, string kind)
        {
            ct.ThrowIfCancellationRequested();
            var old = msg.Embeds.FirstOrDefault();
            var body = old?.Description ?? msg.Content.Split('\n', 2).ElementAtOrDefault(1);
            if (string.IsNullOrWhiteSpace(body)) throw new ActionFailure("preview_body_missing");
            var ping = $"<@{recipient}> ";
            if (body.StartsWith(ping)) body = body[ping.Length..];
            if (kind == "moderation_staff_log") body = Moderation.LogMessage(90001, settings).Summary!;
            var appearance = kind.StartsWith("welcome_", StringComparison.Ordinal) ? MessageCard.Welcome(settings) : style;
            var card = appearance.Build(body, old?.Title, old?.Footer?.Text);
            await msg.ModifyAsync(p => { p.Content = Label(kind); p.Embed = card; p.AllowedMentions = AllowedMentions.None; });
            updated++;
        }
        foreach (var delivery in deliveries) {
            var kind = delivery.Text("kind");
            if (delivery.Text("route") == "dm" || kind == "welcome_test" || kind.StartsWith("orbat_")) continue;
            await Update(await Read(delivery), kind);
        }
        var user = await client.Rest.GetUserAsync(ulong.Parse(recipient));
        var dm = await user.CreateDMChannelAsync();
        var labels = deliveries.Where(d => d.Text("route") == "dm").Select(d => d.Text("kind")).ToDictionary(Label);
        foreach (var msg in (await dm.GetMessagesAsync(50).FlattenAsync()).OfType<IUserMessage>()) {
            if (msg.Author.Id == client.CurrentUser.Id && labels.Remove(msg.Content.Split('\n')[0], out var kind))
                await Update(msg, kind);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { stage = "cards_updated", updated, missingDirectMessages = labels.Count }));
    }
}
