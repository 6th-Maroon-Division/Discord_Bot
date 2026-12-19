using Discord;
using Discord.WebSocket;
using SixMd.Bot;
using SixMd.Bot.VisualPreview;
using DiscordConfig = SixMd.Bot.DiscordConfig;
using System.Text.Json;
using System.Runtime.InteropServices;

if (args.SequenceEqual(new[] { "--help" })) { Console.WriteLine("Usage: run from bot root: dotnet run --project tools/SixMd.Bot.VisualPreview -- [--minutes 90] [--resume RUN_ID | --restyle RUN_ID]"); return 0; }
var restyle = false; var minutes = 90; string? resume = null;
for (var i = 0; i < args.Length; i += 2) {
    if (i + 1 >= args.Length) { Console.Error.WriteLine("Expected --minutes N or --resume RUN_ID."); return 2; }
    if (args[i] == "--minutes" && int.TryParse(args[i + 1], out var duration)) minutes = duration;
    else if ((args[i] == "--resume" || args[i] == "--restyle") && System.Text.RegularExpressions.Regex.IsMatch(args[i + 1], "^[0-9]{8}-[0-9]{6}$")) { resume = args[i + 1]; restyle = args[i] == "--restyle"; }
    else { Console.Error.WriteLine("Unknown preview option."); return 2; }
}
if (minutes is < 1 or > 180) { Console.Error.WriteLine("Use --minutes 1..180."); return 2; }
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var signal = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Cancel(); });
try {
    var bootstrap = Bootstrap.Load() with { ApiUrl = new Uri("http://127.0.0.1:3000/api/") };
    if (!bootstrap.ApiUrl.IsLoopback) throw new InvalidOperationException("Visual previews require a loopback API.");
    using var websiteHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    IWebsite local = new WebsiteClient(websiteHttp, bootstrap) { Timeout = TimeSpan.FromSeconds(120) };
    var configured = await local.Get<DiscordConfig>("discord/config", stop.Token);
    ConfigurationManager.Validate(configured);
    using var client = new DiscordSocketClient(new DiscordSocketConfig { GatewayIntents = GatewayIntents.Guilds | GatewayIntents.DirectMessages | GatewayIntents.GuildMessageReactions, LogLevel = LogSeverity.Warning });
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
    client.Log += _ => Task.CompletedTask;
    await client.LoginAsync(TokenType.Bot, bootstrap.DiscordToken);
    await client.StartAsync();
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(60), stop.Token);
    var guild = client.GetGuild(ulong.Parse(configured.Settings.GuildId)) ?? throw new ActionFailure("preview_guild_missing");
    string Route(string configuredId, string fallback) {
        if (ulong.TryParse(configuredId, out var id) && guild.GetTextChannel(id) is { } known) return known.Id.ToString();
        var matches = guild.TextChannels.Where(c => c.Name == fallback).ToArray();
        return matches.Length == 1 ? matches[0].Id.ToString() : throw new ActionFailure("preview_route_missing_" + fallback.Replace('-', '_'));
    }
    var welcome = Route(configured.Settings.WelcomeChannelId, "welcome");
    var announcement = Route(configured.Settings.AnnouncementChannelId, "mission-announcement");
    var staff = Route(configured.Settings.StaffLogChannelId, "honeypot-logs");
    var training = Route(configured.Settings.TrainingNotificationChannelId, "discord-training-test");
    var promotion = Route(configured.Settings.PromotionNotificationChannelId, "promotion-announcement");
    var control = Route("", "admin-test");
    var menuChannel = configured.Settings.Menus.Length > 0 ? ConfigurationManager.Menus(configured.Settings)[0].ChannelId : control;
    var run = resume ?? DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
    var scope = new InteractionScope("visual:" + run + ":");
    var folder = Path.Combine(Directory.GetCurrentDirectory(), "state", "visual-preview", run); Directory.CreateDirectory(folder);
    using var state = new StateStore(Path.Combine(folder, "journal"));
    using var timeoutHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    var realDiscord = new DiscordNetAdapter(client, new(timeoutHttp, bootstrap.DiscordToken, TimeProvider.System));
    var discord = new PreviewDiscord(realDiscord, bootstrap.AlertUserId, run, Path.Combine(folder, "manifest.json"));
    var menu = configured.Settings.Menus.FirstOrDefault();
    if (menu.ValueKind == JsonValueKind.Undefined) menu = Wire.Element(new RoleMenu("visual-preview", "Choose your interests — visual test", "React below to see how the role menu looks. Reactions in this preview do not change roles.", menuChannel, true,
        [new("🎮", "Arma operations", "200000000000000001"), new("🧭", "Training", "200000000000000002"), new("🚁", "Aviation", "200000000000000003")]));
    var settings = configured.Settings with { WebsiteUrl = "http://127.0.0.1:3000", WelcomeEnabled = true, WelcomeReturning = true, WelcomeChannelId = welcome,
        AnnouncementsEnabled = true, AnnouncementChannelId = announcement, TrainingNotificationChannelId = training, PromotionNotificationChannelId = promotion,
        StaffLogChannelId = staff, HoneypotEnabled = false, DefaultRoleIds = [], MembershipRoleIds = [], ExemptRoleIds = [], Menus = [menu],
        SignupEnabled = true, AvailabilityEnabled = true, FreshnessSeconds = 86400 };
    var cards = restyle ? new PreviewCards(client, run, folder) : null;
    if (cards != null) settings = await cards.Artwork(settings);
    var website = new PreviewWebsite(local, configured with { Settings = settings }, bootstrap.AlertUserId) { AnnouncementChannel = announcement };
    var config = new ConfigurationManager(website, state, discord, TimeProvider.System);
    await config.Verify(stop.Token);
    Diagnostics.Write(Console.Out, "preview", new("ok", "dev_routes_verified"));
    // The sole real domain write creates an explicitly labelled local roster for the real image endpoint.
    if (resume == null) {
        var created = await local.Post<JsonElement>("orbats", new { name = "[VISUAL TEST " + run + "] Operation Cinder",
        description = "Synthetic visual-test operation. Secure the crossing, escort the convoy and extract the reconnaissance team.",
        startsAtUtc = DateTime.UtcNow.AddHours(3).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), endsAtUtc = DateTime.UtcNow.AddHours(6).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), timezone = "Europe/Berlin", isSideOp = true,
        bluforCountry = "United Kingdom", bluforRelationship = "Friendly", opforCountry = "Insurgent forces", opforRelationship = "Hostile", iedThreat = "Medium", civilianRelationship = "Neutral", rulesOfEngagement = "PID", airspace = "Contested",
        squads = new[] { new { name = "Vanguard — Command", orderIndex = 0, slots = Enumerable.Range(0, 3).Select(i => new { orderIndex = i, maxSignups = 1 }).ToArray() },
            new { name = "Alpha — Rifle section", orderIndex = 1, slots = Enumerable.Range(0, 8).Select(i => new { orderIndex = i, maxSignups = 2 }).ToArray() } } }, stop.Token);
    website.OrbatId = created.Number("id");
    if (website.OrbatId <= 0) throw new ActionFailure("preview_fixture_creation_failed");
    File.WriteAllText(Path.Combine(folder, "fixture.json"), Wire.Element(new { orbatId = website.OrbatId, runId = run, api = bootstrap.ApiUrl.GetLeftPart(UriPartial.Authority) }).GetRawText());
    } else {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "fixture.json")));
        website.OrbatId = fixture.RootElement.Number("orbatId");
        if (website.OrbatId <= 0) throw new ActionFailure("preview_fixture_missing");
    }
    var effects = new Effects(discord, state, TimeProvider.System); var locks = new KeyedLocks();
    using var mediaHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(120) };
    var announcements = new Announcements(website, discord, state, config, effects, new(mediaHttp), locks);
    var roles = new RolesAndNames(website, discord, state, config, effects, locks, TimeProvider.System);
    var notifications = new Notifications(website, discord, state, config);
    var members = new MemberInteractions(website, state, config); var ui = new InteractionUi(members, config, scope); var flow = new SignupFlow(members);
    client.InteractionCreated += async interaction => {
        if (interaction.User.Id.ToString() != bootstrap.AlertUserId) {
            if (interaction is SocketMessageComponent c && (scope.Decode(c.Data.CustomId) != null))
                await c.RespondAsync(embed: ui.Card("This visual test is reserved for its test recipient."), ephemeral: true, allowedMentions: AllowedMentions.None);
            return;
        }
        try {
            if (interaction is SocketModal modal && (scope.Decode(modal.Data.CustomId)?.StartsWith($"availability-save:{website.OrbatId}:") == true)) { await ui.Modal(modal, stop.Token); return; }
            if (interaction is not SocketMessageComponent component) return;
            var decoded = scope.Decode(component.Data.CustomId);
            if (decoded == null) return;
            if (!decoded.StartsWith("preview:")) {
                if (decoded.Split(':').ElementAtOrDefault(1) == website.OrbatId.ToString()) await ui.Component(component, stop.Token);
                return;
            }
            var action = decoded[8..];
            if (action == "stop") { await component.RespondAsync(embed: ui.Card("Visual test stopped. The example messages remain for inspection."), ephemeral: true); stop.Cancel(); return; }
            if (action == "errors") {
                await component.RespondAsync(embed: ui.Card(string.Join("\n\n", new[] { (404, "not_found"), (409, "conflict"), (503, "unavailable"), (403, "forbidden") }.Select(e => $"**{e.Item1}**\n" + ui.Error(new(e.Item1, e.Item2, null)))) + "\n\n**Configuration unavailable**\nAction unavailable: configuration_stale"), ephemeral: true, allowedMentions: AllowedMentions.None); return;
            }
            if (action.StartsWith("availability")) {
                website.Note = action == "availability-empty" ? Wire.Element(null!) : Wire.Element(new { status = "late_unsure", reason = "Visual-test note only — this is not saved to your website profile.", lateMinutes = 15, leaveEarlyMinutes = 10 });
                await component.RespondAsync(embed: ui.Card("Open the private availability screen, then try Absent, Unsure and Late / leaving early. Submitting updates only this preview. Negative or blank timing estimates show the real validation errors."), ephemeral: true,
                    components: scope.Encode(new ComponentBuilder().WithButton("Open availability", $"availability:{website.OrbatId}").Build()), allowedMentions: AllowedMentions.None); return;
            }
            website.Scenario = action == "no-slots" ? "no-slots" : "empty";
            website.CurrentSlot = action is "existing" or "cancel" ? 1002 : null;
            var view = await flow.Handle(component.Id.ToString(), bootstrap.AlertUserId, website.OrbatId, [action == "cancel" ? "cancel" : "signup", website.OrbatId.ToString()], null, stop.Token);
            await component.RespondAsync(embed: ui.Card(view.Text), ephemeral: true, components: scope.Encode(view.Controls ?? new ComponentBuilder().Build()), allowedMentions: AllowedMentions.None);
        } catch (Exception error) when (!stop.IsCancellationRequested) {
            Diagnostics.Write(Console.Out, "preview_interaction", Diagnostics.Failure(error));
            if (!interaction.HasResponded) await interaction.RespondAsync(embed: ui.Card("Visual preview could not complete this screen. No website mutation was queued."), ephemeral: true, allowedMentions: AllowedMentions.None);
        }
    };
    async Task Sample(string label, Func<Task> send) { discord.Label = label; await send(); Diagnostics.Write(Console.Out, "preview_sample", new("ok", label)); }
    if (resume == null) {
    await Sample("welcome_new_member", () => roles.Welcome(new("preview-welcome-new", "welcome", Wire.Element(new { member = bootstrap.AlertUserId })), stop.Token));
    await Sample("welcome_returning_member", () => roles.Welcome(new("preview-welcome-returning", "welcome", Wire.Element(new { member = bootstrap.AlertUserId, returning = true })), stop.Token));
    await Sample("welcome_test", () => roles.Welcome(new("preview-welcome-test", "welcome", Wire.Element(new { member = bootstrap.AlertUserId })), stop.Token, preview: true));
    await Sample("reaction_menu", async () => { await announcements.PublishMenu(new() { Id = 101, Kind = "menu.publish", Payload = Wire.Element(new { menuId = ConfigurationManager.Menus(settings)[0].Id }) }, stop.Token); });
    var publication = new DiscordClaimedCommand { Id = 201, Kind = "announcement.publish", Payload = Wire.Element(new { orbatId = website.OrbatId, channelId = announcement, missionText = "Operation Cinder is ready. Read the brief and choose your slot.", mention = "none" }) };
    await Sample("orbat_publication", async () => { var result = await announcements.Command(publication, stop.Token); website.ExistingMessage = result["messageId"]; });
    foreach (var (kind, id, label) in new[] { ("announcement.refresh", 202, "orbat_refresh"), ("announcement.reping", 203, "orbat_reping"), ("announcement.repost", 204, "orbat_repost") }) {
        if (kind != "announcement.repost") {
            // Keep each final visual example instead of overwriting the earlier sample.
            var seed = await announcements.Command(publication with { Id = id + 1000 }, stop.Token); website.ExistingMessage = seed["messageId"];
        }
        await Sample(label, async () => { await announcements.Command(publication with { Id = id, Kind = kind, Payload = Wire.Element(new { orbatId = website.OrbatId, channelId = announcement, missionText = label switch { "orbat_refresh" => "Updated briefing — roster refresh without a new ping.", "orbat_reping" => "Reminder: Operation Cinder starts soon. Confirm your slot.", _ => "Recovered announcement — replacement without a ping." }, mention = "none" }) }, stop.Token); });
    }
    website.Snapshot = website.Snapshot with { Settings = settings with { SignupEnabled = false, AvailabilityEnabled = false } }; await config.Verify(stop.Token);
    await Sample("orbat_controls_unavailable", async () => { await announcements.Command(publication with { Id = 205 }, stop.Token); });
    website.Snapshot = website.Snapshot with { Settings = settings }; await config.Verify(stop.Token);
    foreach (var (kind, id, label) in new[] { ("announcement.publish", 301, "personal_orbat_published"), ("announcement.reping", 302, "personal_orbat_reminder") }) {
        await state.Put(new("command:" + id, "command", Wire.Element(new { kind }), "done"), stop.Token);
        await Sample(label, async () => { await notifications.Orbat(new("preview-notify:" + id, "notify.orbat", Wire.Element(new { commandId = id, orbatId = website.OrbatId, channelId = announcement })), stop.Token); });
    }
    foreach (var type in new[] { "training.scheduled", "training.updated", "training.reminder_due", "training.cancelled" }) {
        website.Stamp = DateTimeOffset.UtcNow; website.TrainingStatus = type == "training.cancelled" ? "cancelled" : "scheduled";
        var ev = new DomainEvent((401 + Array.IndexOf(new[] { "training.scheduled", "training.updated", "training.reminder_due", "training.cancelled" }, type)).ToString(), type, website.Stamp,
            Wire.Element(new { sessionId = 7, version = website.Stamp, startsAt = website.StartsAt, reminderRosterId = 1, recipients = new[] { new { userId = 2, trainingRequestId = 2147483000 } } }));
        await Sample(type.Replace('.', '_'), () => notifications.Training(ev, TimeProvider.System, stop.Token));
    }
    await Sample("promotion", () => notifications.Promotion("preview-promotion", new("501", "user.rank_changed", DateTimeOffset.UtcNow, Wire.Element(new { changeType = "promotion", userId = 2, discordUserId = bootstrap.AlertUserId, newRankId = 2 })), website.Member, stop.Token));
    await Sample("moderation_staff_log", async () => { await discord.Send(staff, Moderation.LogMessage(90001, settings), stop.Token); });
    var alerts = new OutageAlerts(discord, state, bootstrap.AlertUserId, TimeProvider.System);
    await Sample("website_outage", () => alerts.Update(false, false, stop.Token));
    await Sample("expired_configuration", () => alerts.Update(false, true, stop.Token));
    await Sample("website_recovered", () => alerts.Update(true, false, stop.Token));
    } else if (cards != null) {
        await cards.Refresh(settings, bootstrap.AlertUserId, stop.Token);
    } else {
        // Refresh only this run's own public controls; no samples are reposted.
        using var previous = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")));
        var refreshed = new HashSet<string>();
        foreach (var delivery in previous.RootElement.GetProperty("deliveries").EnumerateArray()) {
            var channelId = delivery.Text("route"); var messageId = delivery.Text("messageId");
            if (channelId == "dm" || messageId.Length == 0 || !refreshed.Add(messageId)) continue;
            var channel = await client.Rest.GetChannelAsync(ulong.Parse(channelId)) as IMessageChannel;
            if (channel == null || await channel.GetMessageAsync(ulong.Parse(messageId)) is not IUserMessage existing || existing.Author.Id != client.CurrentUser.Id || !existing.Content.Contains("[VISUAL TEST · " + run)) throw new ActionFailure("preview_resume_message_mismatch");
            var card = existing.Embeds.FirstOrDefault(e => e.Image != null && e.Fields.Any(f => f.Name == "Participation"));
            if (card != null) {
                // Embedded files may be omitted from attachment metadata. Reupload the
                // local fixture image when refreshing an announcement's controls.
                var image = await new MediaDownloader(mediaHttp).Image(settings.WebsiteUrl + $"/orbats/{website.OrbatId}/opengraph-image", settings.WebsiteUrl, stop.Token);
                var buttons = existing.Components.OfType<ActionRowComponent>().SelectMany(r => r.Components).OfType<ButtonComponent>().ToArray();
                await realDiscord.Edit(channelId, messageId, new(existing.Content, card.Footer?.Text ?? "visual:" + run, [], [], Image: image, ImageName: "roster.png",
                    OrbatId: website.OrbatId, OrbatUrl: card.Url, Signup: buttons.Any(b => b.Label == "Sign up / Change slot" && !b.IsDisabled),
                    Availability: buttons.Any(b => b.Label == "Availability" && !b.IsDisabled), Title: card.Title, Summary: card.Description,
                    Schedule: card.Fields.FirstOrDefault(f => f.Name == "Schedule").Value, InteractionPrefix: "visual:" + run + ":"), stop.Token);
            } else if (existing.Components.Count > 0) await existing.ModifyAsync(p => p.Components = scope.Encode(existing.Components));
        }
    }
    discord.Label = "interactive_screens";
    var controls = new ComponentBuilder().WithButton("Sign up — new member", "preview:empty", row: 0).WithButton("Change an existing slot", "preview:existing", row: 0)
        .WithButton("Cancel / keep signup", "preview:cancel", row: 0).WithButton("No slots available", "preview:no-slots", row: 0)
        .WithButton("Availability — no note", "preview:availability-empty", row: 1).WithButton("Availability — existing note", "preview:availability-existing", row: 1)
        .WithButton("API / offline error messages", "preview:errors", row: 2).WithButton("Stop visual test", "preview:stop", ButtonStyle.Danger, row: 2).Build();
    controls = scope.Encode(controls);
    var galleryText =
        $"**VISUAL TEST · {run} · Interactive gallery**\nExamples have been posted in <#{welcome}>, <#{announcement}>, <#{training}>, <#{promotion}>, <#{staff}> and <#{menuChannel}>. Check your DMs for personal notifications and outage alerts.\n\nUse the buttons below to inspect private squad/slot pickers (including pagination, full/restricted/temporary roles), cancellation, availability status buttons and all three modal layouts. Signup and availability changes affect only synthetic preview state. Role reactions have no assignment handler.\n\nChannel mentions are rendered with notifications suppressed. Roles, nicknames, bans, timeouts, cleanup and bulk operations are not executed; those actions have no additional Discord message types beyond the staff-log example.\n\nLive screen responses remain available for {minutes} minutes, or until you stop the test. The roster image comes from the actual localhost API. Reopen private test screens after a reconnect.";
    IUserMessage index;
    var controlChannel = (IMessageChannel)guild.GetTextChannel(ulong.Parse(control));
    if (resume == null) index = await controlChannel.SendMessageAsync(galleryText, components: controls, allowedMentions: AllowedMentions.None);
    else {
        using var previousIndex = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "index.json")));
        var previousId = previousIndex.RootElement.Text("url").Split('/').Last();
        index = await controlChannel.GetMessageAsync(ulong.Parse(previousId)) as IUserMessage ?? throw new ActionFailure("preview_index_missing");
        if (index.Author.Id != client.CurrentUser.Id) throw new ActionFailure("preview_index_mismatch");
        await index.ModifyAsync(p => { p.Content = galleryText; p.Components = controls; p.AllowedMentions = AllowedMentions.None; });
    }
    File.WriteAllText(Path.Combine(folder, "index.json"), Wire.Element(new { url = index.GetJumpUrl(), minutes, orbatId = website.OrbatId, deliveries = discord.Deliveries.Count }).GetRawText());
    Console.WriteLine(Wire.Element(new { stage = "preview_ready", indexUrl = index.GetJumpUrl(), minutes, deliveries = discord.Deliveries.Count, localOrbatId = website.OrbatId }).GetRawText());
    try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
    await client.StopAsync();
    Diagnostics.Write(Console.Out, "preview", new("ok", "preview_stopped"));
    return 0;
} catch (Exception error) {
    Diagnostics.Write(Console.Error, "preview", Diagnostics.Failure(error));
    return 1;
}
