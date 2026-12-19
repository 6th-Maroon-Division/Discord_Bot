using System.Text.Json;
using System.Text.RegularExpressions;

namespace SixMd.Bot;

public static class WelcomeMessage
{
    private static readonly string DefaultTemplate = ReadDefault();

    private static string ReadDefault()
    {
        using var schema = JsonDocument.Parse(typeof(WelcomeMessage).Assembly.GetManifestResourceStream("SixMd.Bot.config-schema.json")!);
        return schema.RootElement.GetProperty("properties").GetProperty("welcomeTemplate").GetProperty("default").GetString()!;
    }

    public static string Render(DiscordSettings settings, string member, string server)
    {
        var template = settings.WelcomeTemplate;
        if (template == DefaultTemplate) {
            if (settings.RecruiterRoleId.Length == 0) template = template.Replace("{recruiter_role}", "the recruitment team");
            if (settings.RecruitLobbyId.Length == 0) template = template.Replace(" Questions? Visit {recruit_lobby}.", "");
            if (settings.GuidebookUrl.Length == 0) template = template.Replace("[Guidebook]({guidebook_url}) | ", "");
            if (settings.RulesChannelId.Length == 0) template = template.Replace(" | Rules: {rules_channel}", "").Replace("Rules: {rules_channel}", "");
        }

        // Treat values as literal text, even when a server name contains another placeholder.
        var text = Regex.Replace(template, @"\{[a-z_]+\}", match => match.Value switch {
            "{member}" => $"<@{member}>",
            "{server}" => server,
            "{recruiter_role}" => settings.RecruiterRoleId.Length > 0 ? $"<@&{settings.RecruiterRoleId}>" : "",
            "{recruit_lobby}" => settings.RecruitLobbyId.Length > 0 ? $"<#{settings.RecruitLobbyId}>" : "",
            "{rules_channel}" => settings.RulesChannelId.Length > 0 ? $"<#{settings.RulesChannelId}>" : "",
            "{guidebook_url}" => settings.GuidebookUrl,
            _ => match.Value
        }).Trim();
        if (text.Length == 0) throw new ActionFailure("welcome_empty");
        if (text.Length > 2000) throw new ActionFailure("welcome_too_long");
        return text;
    }
}
