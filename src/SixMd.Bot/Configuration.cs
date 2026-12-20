using System.Text.Json;
using System.Text.RegularExpressions;
namespace SixMd.Bot;
public sealed record MenuEntry(string Emoji, string Label, string RoleId);
public sealed record RoleMenu(string Id, string Title, string Description, string ChannelId, bool SingleChoice, MenuEntry[] Entries);
public sealed record Issue(string Code, string Severity, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Field = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ResourceId = null);
public sealed record Capability(string CapabilityName, bool Granted);
public sealed record InventoryItem(string Id, string Name, bool Manageable);
public sealed record Inventory(InventoryItem[] Roles, InventoryItem[] Channels, Capability[] Permissions, DateTimeOffset ObservedAt, Issue[] Issues);
public sealed class ConfigurationManager(IWebsite website, StateStore store, IDiscord discord, TimeProvider clock)
{
    private string? cachedGuild;
    public DiscordConfig? Current { get; private set; }
    public DateTimeOffset VerifiedAt { get; private set; }
    public Inventory? Inventory { get; private set; }
    public JsonElement[] RankMappings { get; private set; } = [];
    public Issue[] ValidationIssues { get; private set; } = [];
    public TimeSpan FreshnessRemaining => Current == null ? TimeSpan.Zero : TimeSpan.FromSeconds(Current.Settings.FreshnessSeconds) - (clock.GetUtcNow() - VerifiedAt);
    public bool Fresh => Current != null && clock.GetUtcNow() - VerifiedAt < TimeSpan.FromSeconds(Current.Settings.FreshnessSeconds);
    public void RequireRevision(int revision) { RequireFresh(); if (Current!.Revision != revision) throw new ActionFailure("configuration_changed"); }
    public void RequireFresh() { if (!Fresh) throw new ActionFailure("configuration_stale"); }
    public async Task LoadCache(CancellationToken ct)
    {
        var state = await store.Read(ct);
        RankMappings = state.RankMappings;
        var cached = state.Configuration;
        cachedGuild = cached?.Snapshot.Settings.GuildId;
        // A protocol upgrade needs a fresh website snapshot; preserve all recovery work.
        if (cached != null && cached.Snapshot.SchemaVersion == 2) { Validate(cached.Snapshot); Current = cached.Snapshot; VerifiedAt = cached.VerifiedAt; }
    }
    public async Task Verify(CancellationToken ct)
    {
        var candidate = await website.Get<DiscordConfig>("discord/config", ct);
        try { Validate(candidate); }
        catch (ActionFailure failure) { ValidationIssues = [new(failure.Code, "error")]; throw; }
        if ((Current?.Settings.GuildId ?? cachedGuild) is { Length: > 0 } previousGuild && candidate.Settings.GuildId != previousGuild) throw new ActionFailure("guild_changed");
        var mappings = candidate.Settings.GuildId.Length == 0 ? [] : (await website.All<JsonElement>($"ranks/discord-roles?guildId={candidate.Settings.GuildId}&activeOnly=true", ct)).ToArray();
        var protectedIds = mappings.Select(m => m.Text("discordRoleId")).ToHashSet();
        if (candidate.Settings.DefaultRoleIds.Any(protectedIds.Contains) || Menus(candidate.Settings).Any(m => m.Entries.Any(e => protectedIds.Contains(e.RoleId)))) { ValidationIssues = [new("protected_rank_role", "error")]; throw new ActionFailure("protected_rank_role"); }
        var inventory = candidate.Settings.GuildId.Length == 0 ? new Inventory([], [], [], clock.GetUtcNow(), [new("guild_unconfigured", "warning", "guildId")]) : await discord.Observe(candidate.Settings, ct);
        // Permission problems are reported and checked at each mutation; valid policy can still apply atomically.
        var at = clock.GetUtcNow();
        await store.Change(s => { s.Configuration = new(candidate, at); s.RankMappings = mappings; }, ct);
        Current = candidate; VerifiedAt = at; Inventory = inventory; RankMappings = mappings; ValidationIssues = [];
        if (discord is DiscordNetAdapter adapter) adapter.SetRequestTimeout(TimeSpan.FromSeconds(candidate.Settings.RequestTimeoutSeconds));
        if (website is WebsiteClient client) client.Timeout = TimeSpan.FromSeconds(candidate.Settings.RequestTimeoutSeconds);
    }
    // Discord.Net may return an unnamed placeholder for a guild channel.
    // Preserve IDs and permissions, including inaccessible channels, in the website inventory.
    internal static InventoryItem[] HeartbeatItems(InventoryItem[] items, string fallback) =>
        items.Take(1000).Select(item => {
            var name = string.IsNullOrWhiteSpace(item.Name) ? fallback : item.Name;
            // Website limits are measured in UTF-16 code units.
            if (name.Length > 100) name = name[..(char.IsHighSurrogate(name[99]) ? 99 : 100)];
            return item with { Name = name };
        }).ToArray();

    public async Task Heartbeat(CancellationToken ct)
    {
        if (Current == null || string.IsNullOrEmpty(Current.Settings.GuildId)) return;
        var state = await store.Read(ct);
        var inventory = await discord.Observe(Current.Settings, ct); Inventory = inventory;
        var issues = inventory.Issues.Concat(ValidationIssues).Concat(Fresh ? [] : new[] { new Issue("configuration_stale", "error") }).Take(100).ToArray();
        await website.Post<JsonElement>("discord/heartbeat", new {
            guildId = Current.Settings.GuildId, appliedRevision = Current.Revision, botVersion = "0.2.0", health = ValidationIssues.Length > 0 ? "configuration_failed" : Fresh && issues.Length == 0 ? "healthy" : "degraded",
            metadata = new { roles = HeartbeatItems(inventory.Roles, "Unnamed role"), channels = HeartbeatItems(inventory.Channels, "Unnamed channel") }, metadataObservedAt = inventory.ObservedAt,
            diagnostics = new { configRevision = Current.Revision, supportedSchemaVersions = new[] { 2 }, pendingCount = state.Work.Values.Count(w => w.Phase is not ("done" or "failed" or "superseded")), failedCount = state.Work.Values.Count(w => w.Phase == "failed"), issues,
                permissions = inventory.Permissions.Select(p => new { capability = p.CapabilityName, granted = p.Granted }) }
        }, ct);
    }
    public static RoleMenu[] Menus(DiscordSettings s) => s.Menus.Select(m => m.Deserialize<RoleMenu>(Wire.Json) ?? throw new ActionFailure("invalid_menu")).ToArray();
    public static void Validate(DiscordConfig c)
    {
        if (c.SchemaVersion != 2) throw new ActionFailure("unsupported_schema");
        if (c.Revision < 0 || c.Settings == null) throw new ActionFailure("invalid_configuration");
        var settings = Wire.Element(c.Settings);
        using var schema = JsonDocument.Parse(typeof(ConfigurationManager).Assembly.GetManifestResourceStream("SixMd.Bot.config-schema.json")!);
        CheckSchema(settings, schema.RootElement);
        var s = c.Settings;
        if (s.FreshnessSeconds < s.PollSeconds || !Regex.IsMatch(s.RetryDelays, "^[0-9]+(,[0-9]+){4}$") || s.RetryDelays.Split(',').Any(x => !int.TryParse(x, out var n) || n < 1 || n > 86400) || !s.NicknameFormat.Contains("{name}") || !s.NicknameFormat.Contains("{rank}")) throw new ActionFailure("invalid_configuration");
        foreach (var key in new[] { "guildId", "welcomeChannelId", "recruiterRoleId", "recruitLobbyId", "rulesChannelId", "announcementChannelId", "honeypotChannelId", "staffLogChannelId", "trainingNotificationChannelId", "promotionNotificationChannelId" }) {
            var value = settings.Text(key);
            if (value.Length > 0 && (!Regex.IsMatch(value, "^[0-9]{17,20}$") || !ulong.TryParse(value, out _))) throw new ActionFailure("invalid_snowflake");
        }
        foreach (var url in new[] { s.WebsiteUrl, s.GuidebookUrl }.Where(u => u.Length > 0)) if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not "http" and not "https" || uri.UserInfo.Length > 0) throw new ActionFailure("invalid_url");
        foreach (var url in new[] { s.WelcomeThumbnailUrl, s.WelcomeBannerUrl }.Where(u => u.Length > 0))
            if (!Regex.IsMatch(url, @"^https://[^\s\\/]+(?:/[^\s\\]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || !Uri.TryCreate(url, UriKind.Absolute, out var image) || image.UserInfo.Length > 0)
                throw new ActionFailure("invalid_url");
        foreach (var color in new[] { s.AvailableColor, s.PartialColor, s.FullColor }) if (!Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$")) throw new ActionFailure("invalid_color");
        var menus = Menus(s); var roles = menus.SelectMany(m => m.Entries.Select(e => e.RoleId)).ToArray();
        if (menus.Select(m => m.Id).Distinct().Count() != menus.Length || roles.Distinct().Count() != roles.Length || menus.Any(m => m.Entries.Select(e => e.Emoji).Distinct().Count() != m.Entries.Length) || roles.Intersect(s.DefaultRoleIds.Concat(s.MembershipRoleIds).Concat(s.ExemptRoleIds).Append(s.RecruiterRoleId)).Any() || s.DefaultRoleIds.Intersect(s.MembershipRoleIds).Any()) throw new ActionFailure("protected_menu_role");
        foreach (var role in s.DefaultRoleIds.Concat(s.MembershipRoleIds).Concat(s.ExemptRoleIds).Concat(s.ExemptUserIds).Concat(s.MentionRoleIds).Concat(s.SyncExemptUserIds).Concat(menus.SelectMany(m => m.Entries.Select(e => e.RoleId))).Concat(menus.Select(m => m.ChannelId)))
            if (!ulong.TryParse(role, out _)) throw new ActionFailure("invalid_snowflake");
        var enabled = s.WelcomeEnabled || s.AnnouncementsEnabled || s.HoneypotEnabled || s.NicknameSync || s.RankRoleSync || s.TrainingNotificationChannelId.Length > 0 || s.PromotionNotificationChannelId.Length > 0 || menus.Length > 0 || s.DefaultRoleIds.Length > 0;
        if (enabled && (s.GuildId.Length == 0 || s.WebsiteUrl.Length == 0) || s.WelcomeEnabled && s.WelcomeChannelId.Length == 0 || s.AnnouncementsEnabled && s.AnnouncementChannelId.Length == 0 || s.HoneypotEnabled && (s.HoneypotChannelId.Length == 0 || s.StaffLogChannelId.Length == 0 || s.MembershipRoleIds.Length == 0)) throw new ActionFailure("missing_configuration");
    }
    private static void CheckSchema(JsonElement value, JsonElement schema)
    {
        void Fail() => throw new ActionFailure("invalid_configuration");
        if (schema.TryGetProperty("anyOf", out var choices)) { foreach (var option in choices.EnumerateArray()) { try { CheckSchema(value, option); return; } catch (ActionFailure) { } } Fail(); }
        var type = schema.Text("type");
        if (type == "string") {
            if (value.ValueKind != JsonValueKind.String) Fail(); var text = value.GetString()!;
            if (schema.TryGetProperty("maxLength", out var max) && text.Length > max.GetInt32() || schema.TryGetProperty("minLength", out var min) && text.Length < min.GetInt32() || schema.TryGetProperty("pattern", out var pattern) && !Regex.IsMatch(text, pattern.GetString()!)) Fail();
        } else if (type == "integer") {
            if (!value.TryGetInt32(out var n)) Fail(); else if (schema.TryGetProperty("minimum", out var min) && n < min.GetInt32() || schema.TryGetProperty("maximum", out var max) && n > max.GetInt32()) Fail();
        } else if (type == "boolean" && value.ValueKind is not JsonValueKind.True and not JsonValueKind.False) Fail();
        else if (type == "array") {
            if (value.ValueKind != JsonValueKind.Array) Fail();
            var items = value.EnumerateArray().ToArray();
            if (schema.TryGetProperty("maxItems", out var max) && items.Length > max.GetInt32() || schema.TryGetProperty("minItems", out var min) && items.Length < min.GetInt32() || schema.Flag("uniqueItems") && items.Select(i => i.GetRawText()).Distinct().Count() != items.Length) Fail();
            foreach (var item in items) CheckSchema(item, schema.GetProperty("items"));
        } else if (type == "object") {
            if (value.ValueKind != JsonValueKind.Object) Fail();
            var properties = schema.GetProperty("properties");
            foreach (var key in schema.Items("required")) if (!value.TryGetProperty(key.GetString()!, out _)) Fail();
            foreach (var p in value.EnumerateObject()) { if (!properties.TryGetProperty(p.Name, out var ps)) Fail(); else CheckSchema(p.Value, ps); }
        }
        if (schema.TryGetProperty("enum", out var options) && !options.EnumerateArray().Any(o => o.GetRawText() == value.GetRawText())) Fail();
    }
}
