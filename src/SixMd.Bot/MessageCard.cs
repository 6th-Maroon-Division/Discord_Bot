using Discord;

namespace SixMd.Bot;

// Mission announcements have their own roster layout in DiscordNetAdapter.
public sealed record MessageCard(string? Logo, string? Banner)
{
    public static MessageCard From(DiscordSettings? settings) =>
        new(settings?.WelcomeThumbnailUrl, null);

    public static MessageCard Welcome(DiscordSettings settings) =>
        new(settings.WelcomeThumbnailUrl, settings.WelcomeBannerUrl);

    public Embed Build(string text, string? title = null, string? marker = null)
    {
        var card = new EmbedBuilder().WithColor(0x43A55C).WithDescription(text);
        if (!string.IsNullOrEmpty(Logo)) card.WithThumbnailUrl(Logo);
        if (!string.IsNullOrEmpty(Banner)) card.WithImageUrl(Banner);
        if (!string.IsNullOrEmpty(title)) card.WithTitle(title);
        if (!string.IsNullOrEmpty(marker)) card.WithFooter(marker);
        return card.Build();
    }

    public OutgoingMessage Post(string text, string marker, string[]? users = null, string[]? roles = null, string? title = null)
    {
        // Only content can ping. Keep the original allowlist and respect omitted placeholders.
        users ??= [];
        roles ??= [];
        var pings = users.Select(id => $"<@{id}>").Concat(roles.Select(id => $"<@&{id}>"))
            .Where(mention => text.Contains(mention, StringComparison.Ordinal));
        return new(string.Join(" ", pings), marker, users, roles, Title: title, Summary: text, Card: this);
    }
}
