using System.Text.Json;
namespace SixMd.Bot;
public sealed class BulkActions(IWebsite website, IDiscord discord, StateStore store, ConfigurationManager config)
{
    // A receipt can outlive its lease. This path never requests targets or calls Discord.
    public async Task RecoverReceipts(DateTimeOffset now, CancellationToken ct)
    {
        var state = await store.Read(ct);
        foreach (var entry in state.Work.Values.Where(w => w.Kind == "bulk.outcomes" && w.Phase == "pending" && w.Result != null && !(w.Due > now))) {
            try { await Submit(entry, ct); }
            catch (ApiFailure e) when (e.Retryable) {
                // A failed receipt endpoint must not prevent unrelated commands from being claimed.
                var attempts = Math.Min(6, entry.Attempts + 1);
                var delay = RetryPolicy.Delay(config.Current!.Settings, attempts - 1, e.RetryAfter, Random.Shared.NextDouble());
                await store.Put(entry with { Attempts = attempts, Due = now + delay, ErrorCode = e.Code }, ct);
            }
            catch (ApiFailure e) when (e.Status is not 401 and not 403) {
                // Keep the original payload for review. Never substitute another worker's claim.
                await store.Put(entry with { Phase = "failed", ErrorCode = e.Code }, ct);
            }
        }
    }

    private async Task Submit(JournalEntry entry, CancellationToken ct)
    {
        var planId = entry.Result!.Value.Number("planId");
        await website.Post<JsonElement>($"discord/bulk-roles/{planId}/outcomes", entry.Payload, ct);
        await store.Put(entry with { Phase = "done", Due = null, ErrorCode = null }, ct);
    }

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
            next = target.GetProperty("nextPage").ValueKind == JsonValueKind.Null ? null : target.Number("nextPage");
            if (target.GetProperty("recordedOutcomes").ValueKind != JsonValueKind.Null) {
                failed |= target.Items("recordedOutcomes").Any(item => item.Text("status") == "failed");
                continue;
            }
            var receiptKey = $"bulk-outcomes:{command.Id}:{pageIndex}";
            var state = await store.Read(ct);
            if (state.Work.TryGetValue(receiptKey, out var savedPage)) {
                if (savedPage.Payload.Text("claimToken") != command.ClaimToken || savedPage.Payload.Number("generation") != command.Generation)
                    throw new ActionFailure("bulk_claim_changed");
                await Submit(savedPage with { Result = Wire.Element(new { planId = plan.Id }) }, ct);
                failed |= savedPage.Payload.Items("outcomes").Any(item => item.Text("status") == "failed");
                continue;
            }
            var skipped = target.Items("skippedBanMemberIds").Select(x => x.GetString()!).ToHashSet();
            var members = target.Items("memberIds").Select(x => x.GetString()!).Concat(skipped).ToArray();
            var roles = target.Items("roleIds").Select(x => x.GetString()!).ToArray(); var outcomes = new List<object>();
            async Task<JournalEntry> SaveReceipt()
            {
                var receipt = Wire.Element(new { claimToken = command.ClaimToken, generation = command.Generation, page = pageIndex, outcomes });
                var entry = new JournalEntry(receiptKey, "bulk.outcomes", receipt, Result: Wire.Element(new { planId = plan.Id }));
                await store.Put(entry, CancellationToken.None);
                return entry;
            }
            foreach (var member in members) {
                try {
                    if (skipped.Contains(member) || (await store.Read(ct)).BannedMembers.Contains(member)) { outcomes.Add(new { memberId = member, status = "skipped" }); continue; }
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
                catch (Exception e) when (e is ApiFailure { Status: 403 or 409 } or OperationCanceledException) {
                    // Lease cancellation can interrupt a Discord write. Preserve known outcomes
                    // and explicitly flag the interrupted member instead of assuming success.
                    outcomes.Add(new { memberId = member, status = "failed", errorCode = "execution_interrupted" });
                    foreach (var remaining in members.Skip(outcomes.Count)) outcomes.Add(new { memberId = remaining, status = "skipped" });
                    var interrupted = await SaveReceipt();
                    if (!ct.IsCancellationRequested) await Submit(interrupted, ct);
                    throw;
                }
            }
            await Submit(await SaveReceipt(), ct);
        }
        if (failed) throw new ActionFailure("bulk_partial_failure");
    }
}
