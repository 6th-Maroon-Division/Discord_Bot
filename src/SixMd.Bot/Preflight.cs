using System.Text.Json;
namespace SixMd.Bot;
// GET-only website checks; never opens recovery state or constructs action workers.
public sealed class Preflight(IWebsite website, Func<CancellationToken, Task<IDiscord>> connect)
{
    public async Task<int> Run(TextWriter output, CancellationToken ct)
    {
        var failures = 0;
        void Emit(string stage, Diagnostic result) { Diagnostics.Write(output, stage, result); if (result.Status == "error") failures++; }
        DiscordConfig snapshot;
        try {
            Emit("website_config", new("info", "fetching_configuration"));
            snapshot = await website.Get<DiscordConfig>("discord/config", ct);
            ConfigurationManager.Validate(snapshot);
            if (website is WebsiteClient client) client.Timeout = TimeSpan.FromSeconds(snapshot.Settings.RequestTimeoutSeconds);
            Emit("website_config", new("ok", "configuration_valid"));
        } catch (Exception error) when (!ct.IsCancellationRequested) { Emit("website_config", Diagnostics.Failure(error)); Emit("check_complete", new("error", "preflight_failed")); return 1; }
        var settings = snapshot.Settings;
        JsonElement[] mappings = [];
        if (settings.GuildId.Length == 0) Emit("guild", new("error", "guild_unconfigured", Field: "guildId"));
        else try {
            mappings = (await website.All<JsonElement>($"ranks/discord-roles?guildId={settings.GuildId}&activeOnly=true", ct)).ToArray();
            var protectedIds = mappings.Select(m => m.Text("discordRoleId")).ToHashSet();
            if (settings.DefaultRoleIds.Any(protectedIds.Contains) || ConfigurationManager.Menus(settings).Any(m => m.Entries.Any(e => protectedIds.Contains(e.RoleId)))) Emit("rank_mappings", new("error", "protected_rank_role"));
            else Emit("rank_mappings", new("ok", "rank_policy_valid"));
        } catch (Exception error) when (!ct.IsCancellationRequested) { Emit("rank_mappings", Diagnostics.Failure(error)); }
        foreach (var path in new[] { "discord/announcements?limit=1", "discord/menu-messages?limit=1" }.Concat(EventPoller.Aggregates.Select(a => $"events?aggregate={a}&cursor=0&limit=1"))) {
            try { await website.Get<JsonElement>(path, ct); Emit("website_endpoints", new("ok", path.StartsWith("events?") ? "event_feed_available" : "index_available", Field: path.StartsWith("events?") ? path.Split('=')[1].Split('&')[0] : path.Split('?')[0].Replace('/', '.'))); }
            catch (Exception error) when (!ct.IsCancellationRequested) { Emit("website_endpoints", Diagnostics.Failure(error) with { Field = path.StartsWith("events?") ? path.Split('=')[1].Split('&')[0] : path.Split('?')[0].Replace('/', '.') }); }
        }
        try {
            var discord = await connect(ct);
            Emit("discord_gateway", new("ok", "gateway_ready"));
            if (settings.GuildId.Length > 0) {
                Emit("guild_inventory", new("info", "checking_inventory"));
                var inventory = await discord.Observe(settings, ct);
                var roles = ConfigurationManager.HeartbeatItems(inventory.Roles, "Unnamed role");
                var channels = ConfigurationManager.HeartbeatItems(inventory.Channels, "Unnamed channel");
                if (roles.Concat(channels).Any(item => item.Name is not { Length: <= 100 } ||
                    item.Id.Length is < 17 or > 20 || !item.Id.All(char.IsAsciiDigit) || !ulong.TryParse(item.Id, out _)))
                    Emit("heartbeat_metadata", new("error", "invalid_inventory_item"));
                else Emit("heartbeat_metadata", new("ok", "inventory_metadata_valid"));
                foreach (var issue in inventory.Issues) Emit("guild_inventory", new(issue.Severity, issue.Code, issue.ResourceId, issue.Field));
                foreach (var role in mappings.Select(m => m.Text("discordRoleId")).Distinct()) {
                    var item = inventory.Roles.FirstOrDefault(r => r.Id == role);
                    if (item == null || !item.Manageable) Emit("role_hierarchy", new("error", item == null ? "rank_role_missing" : "rank_role_unmanageable", role));
                }
                var required = new List<string>();
                if (settings.RankRoleSync || settings.DefaultRoleIds.Length > 0 || ConfigurationManager.Menus(settings).Length > 0) required.Add("roles.manage");
                if (settings.NicknameSync) required.Add("members.nickname");
                if (settings.HoneypotEnabled) required.AddRange(["members.ban", "members.timeout"]);
                foreach (var capability in required) if (!inventory.Permissions.Any(p => p.CapabilityName == capability && p.Granted)) Emit("guild_permissions", new("error", "required_permission_missing", Field: capability));
                Emit("guild_inventory", new("ok", "inventory_checked"));
            }
        } catch (Exception error) when (!ct.IsCancellationRequested) { Emit("discord_gateway", Diagnostics.Failure(error)); }
        Emit("check_complete", new(failures == 0 ? "ok" : "error", failures == 0 ? "preflight_passed" : "preflight_failed"));
        return failures == 0 ? 0 : 1;
    }
}
