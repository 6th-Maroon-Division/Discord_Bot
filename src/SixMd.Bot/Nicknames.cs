using System.Globalization;
using System.Text.Json;

namespace SixMd.Bot;

public static class Nicknames
{
    private static string RankLabel(JsonElement rank)
    {
        var abbreviation = rank.Text("abbreviation").Trim();
        return abbreviation.Length > 0 ? abbreviation : rank.Text("name").Trim();
    }

    private static string CurrentRank(DiscordMember linked) =>
        linked.UserRank is { ValueKind: JsonValueKind.Object } rank &&
        rank.TryGetProperty("currentRank", out var current) && current.ValueKind == JsonValueKind.Object
            ? RankLabel(current) : "";

    private static string Template(string format, string rank) =>
        rank.Length == 0 && format == "[{rank}] {name}" ? "{name}" : format.Replace("{rank}", rank);

    private static string Fit(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var length = 0;
        foreach (var index in StringInfo.ParseCombiningCharacters(text)) {
            if (index > limit) break;
            length = index;
        }
        return text[..length].TrimEnd();
    }

    public static string Render(string format, DiscordMember linked)
    {
        var template = Template(format, CurrentRank(linked));
        var parts = template.Split("{name}");
        if (parts.Length != 2) return Fit(template.Replace("{name}", (linked.Username ?? "")), 32);
        var available = 32 - parts[0].Length - parts[1].Length;
        var name = available > 0 ? Fit((linked.Username ?? ""), available) : "";
        // Keep the member identifiable even when the configured decoration consumes the full limit.
        return name.Length == 0 ? Fit((linked.Username ?? ""), 32) : parts[0] + name + parts[1];
    }

    public static string? EditedName(string format, DiscordMember linked, IEnumerable<JsonElement> mappings, string nickname, string? previousDisplay)
    {
        var ranks = mappings.Where(m => m.TryGetProperty("rank", out var rank) && rank.ValueKind == JsonValueKind.Object)
            .Select(m => RankLabel(m.GetProperty("rank"))).Append(CurrentRank(linked)).Distinct()
            .OrderByDescending(rank => rank.Length);
        // Prefer the longest matching decoration when two managed abbreviations overlap.
        var patterns = ranks.Select(rank => Template(format, rank).Split("{name}"))
            .Where(p => p.Length == 2 && p[0].Length + p[1].Length > 0).ToArray();
        string Strip(string value)
        {
            foreach (var p in patterns) {
                if (value.Length >= p[0].Length + p[1].Length && value.StartsWith(p[0], StringComparison.Ordinal)
                    && value.EndsWith(p[1], StringComparison.Ordinal))
                    return value[p[0].Length..(value.Length - p[1].Length)].Trim();
            }
            return value.Trim();
        }

        var name = Strip(nickname);
        if (name.Length == 0 || name == (linked.Username ?? "") || name == Strip(Render(format, linked))
            || previousDisplay != null && name == Strip(previousDisplay)) return null;
        return name;
    }
}
