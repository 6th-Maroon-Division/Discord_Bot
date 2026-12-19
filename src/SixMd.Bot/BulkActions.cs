using System.Text.Json;
namespace SixMd.Bot;
public sealed class BulkActions(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config)
{
    public async Task Run(DiscordClaimedCommand command, CancellationToken ct)
    {
        config.RequireFresh();
        var plans = await website.All<DiscordBulkRoleAction>("discord/bulk-roles?requestKey=" + Uri.EscapeDataString(command.Payload.Text("bulkRequestKey")), ct);
        var plan = plans.SingleOrDefault() ?? throw new ActionFailure("bulk_missing");
        config.RequireRevision(plan.ConfigRevision);
        if (command.Kind == "bulk.preview") {
            var key = "bulk-snapshot:" + command.Id;
            var state = await store.Read(ct);
            var members = state.Work.TryGetValue(key, out var saved) ? saved.Payload.Items("memberIds").Select(x => x.GetString()!).ToArray() : await discord.Members(plan.GuildId, ct);
            if (members.Length > 10000) throw new ActionFailure("bulk_preview_too_large");
            await store.Put(new(key, "bulk.snapshot", Wire.Element(new { memberIds = members })), ct);
            var pages = Math.Max(1, (members.Length + 99) / 100);
            for (var page = 0; page < pages; page++) {
                config.RequireFresh();
                await website.Post<JsonElement>($"discord/bulk-roles/{plan.Id}/snapshot", new { claimToken = command.ClaimToken, generation = command.Generation, page, memberIds = members.Skip(page * 100).Take(100).ToArray(), final = page == pages - 1 }, ct);
            }
            await store.Put(new(key, "bulk.snapshot", Wire.Element(new { memberIds = members }), "done"), ct);
            return; // final page itself completes preview; generic complete must not be called
        }
        int? next = 0; bool failed = false;
        while (next is { } pageIndex) {
            config.RequireFresh();
            var target = await website.Post<JsonElement>($"discord/bulk-roles/{plan.Id}/targets", new { claimToken = command.ClaimToken, generation = command.Generation, page = pageIndex }, ct);
            if (target.GetProperty("recordedOutcomes").ValueKind != JsonValueKind.Null) { next = target.GetProperty("nextPage").ValueKind == JsonValueKind.Null ? null : target.Number("nextPage"); continue; }
            var skipped = target.Items("skippedBanMemberIds").Select(x => x.GetString()!).ToHashSet();
            var members = target.Items("memberIds").Select(x => x.GetString()!).Concat(skipped).ToArray();
            var roles = target.Items("roleIds").Select(x => x.GetString()!).ToArray(); var outcomes = new List<object>();
            foreach (var member in members) {
                if (skipped.Contains(member) || (await store.Read(ct)).BannedMembers.Contains(member)) { outcomes.Add(new { memberId = member, status = "skipped" }); continue; }
                try {
                    config.RequireFresh();
                    // Revalidate the reviewed set and website ban state before each member, not merely once per page.
                    var fresh = await website.Post<JsonElement>($"discord/bulk-roles/{plan.Id}/targets", new { claimToken = command.ClaimToken, generation = command.Generation, page = pageIndex }, ct);
                    if (!fresh.Items("memberIds").Any(x => x.GetString() == member)) { outcomes.Add(new { memberId = member, status = "skipped" }); continue; }
                    var user = await discord.Member(plan.GuildId, member, ct);
                    if (user == null) { outcomes.Add(new { memberId = member, status = "skipped" }); continue; }
                    var mappings = await website.All<JsonElement>($"ranks/discord-roles?guildId={plan.GuildId}&activeOnly=true", ct);
                    var s = config.Current!.Settings;
                    if (roles.Intersect(s.MembershipRoleIds.Concat(s.ExemptRoleIds).Append(s.RecruiterRoleId).Concat(mappings.Select(m => m.Text("discordRoleId")))).Any()) throw new ActionFailure("role_unsafe");
                    foreach (var role in roles) { config.RequireFresh(); var add = plan.Action == "apply_defaults"; if (user.Roles.Contains(role) != add) await discord.SetRole(plan.GuildId, member, role, add, true, ct); }
                    outcomes.Add(new { memberId = member, status = "applied" });
                } catch (ActionFailure e) { outcomes.Add(new { memberId = member, status = "failed", errorCode = e.Code }); failed = true; }
            }
            var receiptKey = $"bulk-outcomes:{command.Id}:{pageIndex}";
            var state = await store.Read(ct);
            var receipt = state.Work.TryGetValue(receiptKey, out var prior) ? prior.Payload : Wire.Element(new { claimToken = command.ClaimToken, generation = command.Generation, page = pageIndex, outcomes });
            await store.Put(new(receiptKey, "bulk.outcomes", receipt), ct);
            await website.Post<JsonElement>($"discord/bulk-roles/{plan.Id}/outcomes", receipt, ct);
            await store.Put(new(receiptKey, "bulk.outcomes", receipt, "done"), ct);
            next = target.GetProperty("nextPage").ValueKind == JsonValueKind.Null ? null : target.Number("nextPage");
        }
        if (failed) throw new ActionFailure("bulk_partial_failure");
    }
}
