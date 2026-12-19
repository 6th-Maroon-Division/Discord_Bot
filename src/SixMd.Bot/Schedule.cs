using System.Globalization;
using System.Text.Json;
namespace SixMd.Bot;
public static class Schedule
{
    // Matches the supplied website resolveOrbatScheduleWindow semantics, including overnight legacy schedules.
    private static (DateTimeOffset? Day, DateTimeOffset? Start, DateTimeOffset? End) Resolve(JsonElement operation)
    {
        static DateTimeOffset? Date(string text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToUniversalTime() : null;
        var day = Date(operation.Text("eventDate")); var start = Date(operation.Text("startsAtUtc")); var end = Date(operation.Text("endsAtUtc"));
        if (start == null && day != null && TimeOnly.TryParseExact(operation.Text("startTime"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var startTime)) start = new DateTimeOffset(day.Value.UtcDateTime.Date.Add(startTime.ToTimeSpan()), TimeSpan.Zero);
        if (end == null && day != null && TimeOnly.TryParseExact(operation.Text("endTime"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var endTime)) end = new DateTimeOffset(day.Value.UtcDateTime.Date.Add(endTime.ToTimeSpan()), TimeSpan.Zero);
        if (start != null && end != null && end <= start) end = end.Value.AddDays(1);
        return (day, start, end);
    }

    public static string Describe(JsonElement operation)
    {
        var (day, start, end) = Resolve(operation);
        var lines = new List<string>();
        if (start is { } from) lines.Add($"Starts <t:{from.ToUnixTimeSeconds()}:F> (<t:{from.ToUnixTimeSeconds()}:R>)");
        if (end is { } until) lines.Add($"Ends <t:{until.ToUnixTimeSeconds()}:F>");
        if (lines.Count > 0) return string.Join('\n', lines);
        return day is { } date ? date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + " · Time pending" : "Schedule pending";
    }

    public static DateTimeOffset? Cutoff(JsonElement operation)
    {
        var (day, start, end) = Resolve(operation);
        return end ?? start ?? (day == null ? null : new DateTimeOffset(day.Value.UtcDateTime.Date.AddDays(1).AddMilliseconds(-1), TimeSpan.Zero));
    }
}
