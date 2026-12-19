using System.Text.Json;
namespace SixMd.Bot;
public sealed class RolesAndNames(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config, Effects effects, KeyedLocks locks, TimeProvider clock)
{
    private async Task Report(string id, string member, string kind, string status, int attempts, int revision, string? error, CancellationToken ct)
    {
        var fields = new Dictionary<string, object?> { ["eventId"] = id, ["guildId"] = config.Current!.Settings.GuildId, ["configRevision"] = revision, ["kind"] = kind, ["status"] = status, ["attempts"] = attempts, ["occurredAt"] = clock.GetUtcNow(), ["memberId"] = member };
        if (error != null) fields["errorCode"] = error;
        var key = "report:" + id;
        var state = await store.Read(ct);
        var payload = state.Work.TryGetValue(key, out var prior) ? prior.Payload : Wire.Element(fields);
        await store.Put(new(key, "report", payload), ct);
        await ReplayReport(new(key, "report", payload), ct);
    }
    public async Task ReplayReport(JournalEntry work, CancellationToken ct)
    {
        var payload = work.Payload;
        // This older owner-skip payload was rejected by the website and cannot have a receipt.
        if (work.Phase != "done" && payload.Text("kind") == "nickname.sync" && payload.Text("status") == "skipped" && payload.Text("errorCode") == "server_owner") {
            payload = Wire.Element(payload.EnumerateObject().Where(p => p.Name != "errorCode").ToDictionary(p => p.Name, p => p.Value.Clone()));
            work = work with { Payload = payload };
            await store.Put(work, ct);
        }
        await website.Post<JsonElement>("discord/operations", payload, ct);
        await store.Put(work with { Phase = "done" }, ct);
    }
    public Task ReportFailure(JournalEntry work, string errorCode, CancellationToken ct)
    {
        var kind = errorCode == "rank_mapping_missing" ? "rank.sync" : work.Kind switch { "gateway.reaction" => "menu.roles", "gateway.nickname" => "nickname.sync", "gateway.rank" => "rank.sync", "welcome" => "welcome", _ => null };
        return kind == null ? Task.CompletedTask : Report(work.Id, work.Payload.Text("member"), kind, "failed", Math.Clamp(work.Attempts + 1, 1, 6), config.Current!.Revision, errorCode, ct);
    }
    public async Task Join(string member, string eventId, CancellationToken ct)
    {
        // Welcome and role work are independent, including a role permission failure.
        config.RequireFresh();
        var applied = config.Current!;
        var roleKey = "join:" + eventId; var welcomeKey = "welcome:" + eventId;
        await store.Change(s => {
            if (!s.Work.ContainsKey(roleKey)) s.Work[roleKey] = new(roleKey, "join", Wire.Element(new { member, eventId, configRevision = applied.Revision }));
            if (!s.Work.ContainsKey(welcomeKey)) s.Work[welcomeKey] = new(welcomeKey, "welcome", Wire.Element(new { member, eventId, returning = s.SeenMembers.Contains(member) }));
            var syncKey = "join-sync:" + eventId;
            if (!s.Work.ContainsKey(syncKey)) s.Work[syncKey] = new(syncKey, "gateway.rank", Wire.Element(new { member }));
            s.SeenMembers.Add(member);
        }, ct);
    }
    public async Task Welcome(JournalEntry work, CancellationToken ct, bool preview = false)
    {
        config.RequireFresh(); var c = config.Current!; var s = c.Settings; var member = work.Payload.Text("member");
        if (work.Phase == "done") return;
        if (preview && !s.WelcomeEnabled) throw new ActionFailure("feature_disabled");
        if (!s.WelcomeEnabled || work.Payload.Flag("returning") && !s.WelcomeReturning) { await store.Put(work with { Phase = "done" }, ct); return; }
        var text = WelcomeMessage.Render(s, member, discord.GuildName(s.GuildId));
        var message = MessageCard.Welcome(s).Post(text, work.Id, preview ? [] : [member],
            !preview && s.RecruiterRoleId.Length > 0 ? [s.RecruiterRoleId] : [],
            title: preview ? "Welcome test" : null);
        await effects.SendOnce("effect:" + work.Id, s.WelcomeChannelId, message, ct);
        await Report(work.Id, member, "welcome", "succeeded", 1, c.Revision, null, ct);
        await store.Put(work with { Phase = "done" }, ct);
    }
    public async Task AssignJoin(JournalEntry work, CancellationToken ct)
    {
        config.RequireFresh();
        var initialMember = work.Payload.Text("member");
        using var memberFence = CancellationTokenSource.CreateLinkedTokenSource(ct, locks.MemberToken(initialMember));
        if (!(await store.Read(ct)).BannedMembers.Contains(initialMember)) ct = memberFence.Token;
        using var held = await locks.Acquire("member:" + initialMember, ct);
        var c = config.Current!; var s = c.Settings; var member = work.Payload.Text("member");
        if ((await store.Read(ct)).BannedMembers.Contains(member)) { await Report(work.Id, member, "join.roles", "cancelled", Math.Max(1, work.Attempts), c.Revision, null, ct); await store.Put(work with { Phase = "done" }, ct); return; }
        if (work.Payload.Number("configRevision", c.Revision) != c.Revision) {
            await Report(work.Id, member, "join.roles", "cancelled", Math.Clamp(work.Attempts, 1, 3), work.Payload.Number("configRevision"), null, ct);
            await store.Put(work with { Phase = "done" }, ct); return;
        }
        if (work.Due > clock.GetUtcNow()) return;
        var attempt = work.Attempts + 1;
        var user = await discord.Member(s.GuildId, member, ct);
        if (user == null) { await Report(work.Id, member, "join.roles", "skipped", Math.Max(1, work.Attempts), c.Revision, null, ct); await store.Put(work with { Phase = "done" }, ct); return; }
        // Restart reconciliation checks actual roles; completed partial grants are not repeated.
        var missing = s.DefaultRoleIds.Except(user.Roles).ToArray();
        if (missing.Length > 0 && work.Attempts >= 3) {
            await Report(work.Id, member, "join.roles", "failed", 3, c.Revision, "join_roles_exhausted", ct);
            await store.Put(work with { Phase = "failed" }, ct); return;
        }
        var mappings = config.RankMappings;
        if (missing.Any(role => mappings.Any(m => m.Text("discordRoleId") == role))) throw new ActionFailure("protected_rank_role");
        if (missing.Length > 0) await store.Put(work with { Attempts = attempt }, ct);
        string? error = null; TimeSpan? requested = null; bool retryable = false;
        foreach (var role in missing) {
            config.RequireRevision(c.Revision); if ((await store.Read(ct)).BannedMembers.Contains(member)) throw new ActionFailure("honeypot_ban");
            try { await discord.SetRole(s.GuildId, member, role, true, true, ct); }
            catch (ActionFailure e) { error = e.Code; retryable |= e.Retryable; if (e.Wait is { } wait && (requested == null || wait > requested)) requested = wait; }
        }
        if (error == null) {
            await Report(work.Id, member, "join.roles", "succeeded", Math.Clamp(attempt, 1, 3), c.Revision, null, ct);
            await store.Put(work with { Phase = "done", Attempts = attempt }, ct);
            await Sync(member, "join-sync:" + work.Id, ct); return;
        }
        if (attempt < 3 && retryable) {
            var delay = TimeSpan.FromSeconds(attempt == 1 ? s.JoinRetryFirstSeconds : s.JoinRetrySecondSeconds); if (requested > delay) delay = requested.Value;
            await store.Put(work with { Attempts = attempt, Due = clock.GetUtcNow() + delay }, ct); return;
        }
        await Report(work.Id, member, "join.roles", "failed", Math.Clamp(attempt, 1, 3), c.Revision, error, ct);
        await store.Put(work with { Phase = "failed", Attempts = attempt }, ct);
    }
    public async Task Reaction(string member, string channel, string message, string emoji, bool add, string eventId, CancellationToken ct)
    {
        config.RequireFresh(); using var held = await locks.Acquire("member:" + member, ct); var c = config.Current!;
        var references = await website.All<JsonElement>("discord/menu-messages", ct);
        var reference = references.Find(r => r.Text("channelId") == channel && r.Text("messageId") == message);
        if (reference.ValueKind == JsonValueKind.Undefined) return;
        var menu = ConfigurationManager.Menus(c.Settings).FirstOrDefault(m => m.Id == reference.Text("menuId"));
        var entry = menu?.Entries.FirstOrDefault(e => e.Emoji == emoji); if (entry == null) return; // removed entry keeps existing roles
        var mappings = await website.All<JsonElement>($"ranks/discord-roles?guildId={c.Settings.GuildId}&activeOnly=true", ct);
        var guild = c.Settings.GuildId;
        var user = await discord.Member(guild, member, ct);
        if (user == null) return;
        var remove = add && menu!.SingleChoice
            ? menu.Entries.Select(e => e.RoleId).Where(id => id != entry.RoleId && user.Roles.Contains(id)).ToArray()
            : [];
        // Check the entire replacement before removing any existing selection.
        var protectedRoles = mappings.Select(m => m.Text("discordRoleId")).ToHashSet();
        foreach (var role in remove.Prepend(entry.RoleId)) {
            if (protectedRoles.Contains(role)) throw new ActionFailure("protected_menu_role");
            discord.ValidateMenuRole(guild, role);
        }
        foreach (var role in remove) {
            config.RequireRevision(c.Revision);
            await discord.SetRole(guild, member, role, false, true, ct);
        }
        if (user.Roles.Contains(entry.RoleId) != add) {
            config.RequireRevision(c.Revision);
            await discord.SetRole(guild, member, entry.RoleId, add, true, ct);
        }
        await Report(eventId, member, "menu.roles", "succeeded", 1, c.Revision, null, ct);
    }
    public Task ForgetLink(string member, CancellationToken ct) => store.Change(state => {
        state.LinkedUserIds.Remove(member);
        state.NameRevisions.Remove(member);
        state.AcceptedNames.Remove(member);
        state.NicknameEchoes.Remove(member);
    }, ct);

    public async Task Sync(string member, string eventId, CancellationToken ct)
    {
        config.RequireFresh(); var c = config.Current!; var s = c.Settings;
        if (!s.NicknameSync && !s.RankRoleSync) return;
        if (s.SyncExemptUserIds.Contains(member) || (await store.Read(ct)).BannedMembers.Contains(member)) return;
        var linked = (await website.All<DiscordMember>("discord/members?discordId=" + member, ct)).FirstOrDefault();
        if (linked == null) { await ForgetLink(member, ct); return; }
        var user = await discord.Member(s.GuildId, member, ct); if (user == null) return;
        var missingMapping = false;
        if (s.RankRoleSync) {
            var mappings = await website.All<JsonElement>($"ranks/discord-roles?guildId={s.GuildId}&activeOnly=true", ct);
            var rankId = linked.UserRank is { ValueKind: JsonValueKind.Object } rank && rank.TryGetProperty("currentRank", out var current) && current.ValueKind == JsonValueKind.Object ? current.Number("id") : 0;
            var desired = mappings.Where(m => m.Number("rankId") == rankId).Select(m => m.Text("discordRoleId")).ToHashSet();
            missingMapping = rankId > 0 && desired.Count == 0;
            if (!missingMapping) {
                foreach (var role in mappings.Select(m => m.Text("discordRoleId")).Where(r => r.Length > 0).Distinct().OrderByDescending(desired.Contains)) {
                    var add = desired.Contains(role);
                    if (user.Roles.Contains(role) == add) continue;
                    config.RequireRevision(c.Revision);
                    await discord.SetRole(s.GuildId, member, role, add, false, ct);
                }
                await Report("rank:" + eventId, member, "rank.sync", "succeeded", 1, c.Revision, null, ct);
            }
        }
        if (s.NicknameSync) {
            if (user.IsOwner || string.IsNullOrWhiteSpace(linked.Username)) {
                await Report("name:" + eventId, member, "nickname.sync", "skipped", 1, c.Revision, null, ct);
            } else {
                var nickname = Nicknames.Render(s.NicknameFormat, linked);
                config.RequireRevision(c.Revision);
                await store.Change(st => {
                    st.LinkedUserIds[member] = linked.UserId;
                    st.NameRevisions[member] = linked.NameRevision;
                    st.AcceptedNames[member] = linked.Username;
                    st.NicknameEchoes[member] = nickname;
                }, ct);
                if (user.Nickname != nickname) {
                    config.RequireRevision(c.Revision);
                    await discord.SetNickname(s.GuildId, member, nickname, ct);
                }
                await Report("name:" + eventId, member, "nickname.sync", "succeeded", 1, c.Revision, null, ct);
            }
        }
        if (missingMapping) throw new ActionFailure("rank_mapping_missing");
    }

    public async Task NicknameChanged(string member, string? nickname, string eventId, CancellationToken ct,
        int observedRevision = -1, int observedUserId = -1)
    {
        config.RequireFresh();
        var c = config.Current!;
        var s = c.Settings;
        if (!s.NicknameSync || s.SyncExemptUserIds.Contains(member)) return;
        var state = await store.Read(ct);
        if (state.BannedMembers.Contains(member) || state.Work.GetValueOrDefault(eventId)?.Phase == "superseded") return;
        if (nickname == null || !state.AcceptedNames.ContainsKey(member)
            || observedUserId != state.LinkedUserIds.GetValueOrDefault(member)
            || observedRevision != state.NameRevisions.GetValueOrDefault(member)) {
            await Sync(member, eventId, ct);
            return;
        }
        var previous = state.NicknameEchoes.GetValueOrDefault(member);
        if (previous == nickname) return;
        var linked = (await website.All<DiscordMember>("discord/members?discordId=" + member, ct)).FirstOrDefault();
        if (linked == null) { await ForgetLink(member, ct); return; }
        if (!string.IsNullOrWhiteSpace(linked.Username) && linked.UserId == observedUserId && linked.NameRevision == observedRevision) {
            var name = Nicknames.EditedName(s.NicknameFormat, linked, config.RankMappings, nickname, previous);
            if (name != null) {
                // A newer gateway event may have arrived during the member lookup.
                if ((await store.Read(ct)).Work.GetValueOrDefault(eventId)?.Phase == "superseded") return;
                config.RequireRevision(c.Revision);
                try { await website.Patch<JsonElement>($"discord/members/{member}/name", new { nameRevision = observedRevision, username = name }, ct); }
                catch (ApiFailure e) when (e.Status is 409 or 422) { /* Reload the accepted website name below. */ }
            }
        }
        await Sync(member, eventId, ct);
    }
}
