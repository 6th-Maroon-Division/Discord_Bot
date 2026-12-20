using Discord;
using Discord.WebSocket;
using System.Runtime.InteropServices;
namespace SixMd.Bot;
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version")) { Console.WriteLine("6MD bot 0.2.0 (.NET 10 / Discord.Net 3.20.1)"); return 0; }
        if (args.Contains("--help")) { Console.WriteLine("Usage: dotnet run --project src/SixMd.Bot -- [--check | --check-state | --version | --help] [--production-state]\n--check performs read-only website and Discord gateway checks without action workers or recovery-state writes."); return 0; }
        if (args.Any(arg => arg is not ("--check" or "--check-state" or "--production-state"))) { Console.Error.WriteLine("Unknown argument. Use --help."); return 2; }
        var stage = "bootstrap";
        try {
            var bootstrap = Bootstrap.Load();
            Diagnostics.Write(Console.Out, stage, new("ok", "bootstrap_loaded"));
            if (args.Contains("--check")) { stage = "preflight"; return await Check(bootstrap); }
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            using var signal = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
            stage = "recovery_state";
            var production = args.Contains("--production-state");
            var directory = StateStore.SelectDirectory(Path.Combine(Directory.GetCurrentDirectory(), "state"), bootstrap.ApiUrl, production);
            if (args.Contains("--check-state")) {
                var exists = File.Exists(Path.Combine(directory, "recovery.json"));
                Diagnostics.Write(Console.Out, stage, new("ok", exists ? "journal_readable" : "no_existing_journal", Field: production ? "production" : "default"));
                return 0;
            }
            using var state = new StateStore(directory);
            Diagnostics.Write(Console.Out, stage, new("ok", "recovery_state_ready"));
            using var websiteHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            using var timeoutHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            using var mediaHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
            using var client = new DiscordSocketClient(new DiscordSocketConfig {
                GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMembers | GatewayIntents.GuildBans | GatewayIntents.GuildMessages | GatewayIntents.GuildMessageReactions | GatewayIntents.MessageContent | GatewayIntents.DirectMessages,
                AlwaysDownloadUsers = true, MessageCacheSize = 100, LogLevel = LogSeverity.Warning
            });
            var clock = TimeProvider.System; var website = new WebsiteClient(websiteHttp, bootstrap); var discord = new DiscordNetAdapter(client, new(timeoutHttp, bootstrap.DiscordToken, clock));
            var config = new ConfigurationManager(website, state, discord, clock); var locks = new KeyedLocks(); var effects = new Effects(discord, state, clock); var media = new MediaDownloader(mediaHttp);
            var roles = new RolesAndNames(website, discord, state, config, effects, locks, clock); var moderation = new Moderation(website, discord, state, config, media, locks, clock);
            var announcements = new Announcements(website, discord, state, config, effects, media, locks); var bulk = new BulkActions(website, discord, state, config);
            var commands = new CommandExecutor(website, state, config, roles, announcements, moderation, bulk, clock) { TestMemberIdProvider = () => client.CurrentUser.Id.ToString() };
            var runtime = new BotRuntime(website, discord, state, config, roles, moderation, announcements, commands, new(website, state), new(discord, state, bootstrap.AlertUserId, clock), new(website, discord, state, config), clock);
            var interactions = new InteractionUi(new(website, state, config), config);
            // No Discord.Net log message/exception is copied: it may include API request content.
            client.Log += _ => Task.CompletedTask;
            client.UserJoined += u => runtime.Queue("gateway.join", new { member = u.Id.ToString(), guild = u.Guild.Id.ToString() }, "join-event:" + u.Id + ":" + (u.JoinedAt?.ToUnixTimeMilliseconds().ToString() ?? Guid.NewGuid().ToString("N")), stop.Token);
            client.ReactionAdded += (_, _, r) => r.UserId == client.CurrentUser?.Id ? Task.CompletedTask : runtime.Queue("gateway.reaction", new { member = r.UserId.ToString(), channel = r.Channel.Id.ToString(), message = r.MessageId.ToString(), emoji = r.Emote.ToString(), add = true }, ct: stop.Token);
            client.ReactionRemoved += (_, _, r) => r.UserId == client.CurrentUser?.Id ? Task.CompletedTask : runtime.Queue("gateway.reaction", new { member = r.UserId.ToString(), channel = r.Channel.Id.ToString(), message = r.MessageId.ToString(), emoji = r.Emote.ToString(), add = false }, ct: stop.Token);
            client.GuildMemberUpdated += async (before, after) => {
                var previous = await before.GetOrDownloadAsync();
                var member = after.Id.ToString();
                var guild = after.Guild.Id.ToString();
                if (previous?.Nickname != after.Nickname)
                    await runtime.Queue("gateway.nickname", new { member, guild, nickname = after.Nickname }, ct: stop.Token);
                if (previous != null && !previous.Roles.Select(r => r.Id).Order().SequenceEqual(after.Roles.Select(r => r.Id).Order()))
                    await runtime.Queue("gateway.rank", new { member, guild }, ct: stop.Token);
            };
            var backgroundTriggers = new System.Collections.Concurrent.ConcurrentBag<Task>();
            client.MessageReceived += async m => {
                if (m.Author.IsBot || config.Current?.Settings.HoneypotChannelId != m.Channel.Id.ToString()) return;
                await runtime.Queue("gateway.trigger", new { channel = m.Channel.Id.ToString(), message = m.Id.ToString() }, "trigger-event:" + m.Id, stop.Token);
                // Classification can fence an in-flight role retry without waiting behind the work loop.
                var capture = Task.Run(async () => {
                    try { var trigger = await discord.Message(m.Channel.Id.ToString(), m.Id.ToString(), stop.Token); if (trigger != null) await moderation.Trigger(trigger, stop.Token); }
                    catch (Exception e) when (e is ApiFailure or ActionFailure or OperationCanceledException) { /* durable gateway inbox retries or reports the bounded failure */ }
                }, CancellationToken.None);
                backgroundTriggers.Add(capture);
            };
            client.ButtonExecuted += i => interactions.Component(i, stop.Token);
            client.SelectMenuExecuted += i => interactions.Component(i, stop.Token);
            client.ModalSubmitted += m => interactions.Modal(m, stop.Token);
            client.Ready += () => { Diagnostics.Write(Console.Out, "discord_gateway", new("ok", "gateway_ready")); return Task.CompletedTask; };
            client.Disconnected += error => { Diagnostics.Write(Console.Error, "discord_gateway", Diagnostics.Failure(error)); return Task.CompletedTask; };
            stage = "discord_login";
            Diagnostics.Write(Console.Out, stage, new("info", "discord_authenticating"));
            await client.LoginAsync(TokenType.Bot, bootstrap.DiscordToken);
            stage = "discord_gateway";
            Diagnostics.Write(Console.Out, stage, new("info", "gateway_connecting"));
            await client.StartAsync();
            stage = "worker";
            Diagnostics.Write(Console.Out, stage, new("info", "worker_started"));
            try { await runtime.Run(stop.Token); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await client.StopAsync(); await Task.WhenAll(backgroundTriggers); Diagnostics.Write(Console.Out, "shutdown", new("ok", "bot_stopped")); return 0;
        } catch (Exception error) { Diagnostics.Write(Console.Error, stage, Diagnostics.Failure(error)); return 1; }
    }
    private static async Task<int> Check(Bootstrap bootstrap)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var signal = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeoutHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        using var client = new DiscordSocketClient(new DiscordSocketConfig {
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMembers | GatewayIntents.GuildBans | GatewayIntents.GuildMessages | GatewayIntents.GuildMessageReactions | GatewayIntents.MessageContent | GatewayIntents.DirectMessages,
            AlwaysDownloadUsers = false, LogLevel = LogSeverity.Warning
        });
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Ready += () => { ready.TrySetResult(); return Task.CompletedTask; };
        client.Log += message => { if (message.Exception is Discord.Net.WebSocketClosedException { CloseCode: 4013 or 4014 } error) ready.TrySetException(error); return Task.CompletedTask; };
        client.Disconnected += error => { if (!ready.Task.IsCompleted) ready.TrySetException(error); return Task.CompletedTask; };
        try {
            return await new Preflight(new WebsiteClient(http, bootstrap), async ct => {
                Diagnostics.Write(Console.Out, "discord_login", new("info", "discord_authenticating"));
                await client.LoginAsync(TokenType.Bot, bootstrap.DiscordToken).WaitAsync(ct);
                Diagnostics.Write(Console.Out, "discord_gateway", new("info", "gateway_connecting"));
                await client.StartAsync().WaitAsync(ct);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
                return new DiscordNetAdapter(client, new(timeoutHttp, bootstrap.DiscordToken, TimeProvider.System));
            }).Run(Console.Out, stop.Token);
        } finally {
            Console.CancelKeyPress -= cancel;
            try { await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { /* bounded shutdown; never echo SDK messages */ }
        }
    }

}
