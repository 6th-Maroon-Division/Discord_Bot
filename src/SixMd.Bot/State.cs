using System.Text.Json;
using System.Text.Json.Nodes;
namespace SixMd.Bot;

public sealed record JournalEntry(string Id, string Kind, JsonElement Payload, string Phase = "pending", int Attempts = 0, DateTimeOffset? Due = null, JsonElement? Result = null, string? ErrorCode = null);
public sealed record CachedConfiguration(DiscordConfig Snapshot, DateTimeOffset VerifiedAt);
public sealed record Outage(DateTimeOffset StartedAt, bool InitialDelivered = false, bool StaleDelivered = false, bool RecoveryDelivered = false, bool Recovered = false, int Attempts = 0, DateTimeOffset? NextAttemptAt = null);
public sealed class RecoveryState
{
    public bool DeploymentVerified { get; set; }
    public int FormatVersion { get; set; } = 1;
    public JsonElement[] RankMappings { get; set; } = [];
    public CachedConfiguration? Configuration { get; set; }
    public Dictionary<string, string> Cursors { get; set; } = new();
    public Dictionary<string, JournalEntry> Work { get; set; } = new();
    public HashSet<string> BannedMembers { get; set; } = [];
    public HashSet<int> ReleasedCases { get; set; } = [];
    public Dictionary<string, string> NicknameEchoes { get; set; } = new();
    public Dictionary<string, string> AcceptedNames { get; set; } = new();
    public Dictionary<string, int> LinkedUserIds { get; set; } = new();
    public Dictionary<string, int> NameRevisions { get; set; } = new();
    public HashSet<string> SeenMembers { get; set; } = [];
    public Outage? Outage { get; set; }
}
/// <summary>Single-process durable journal. Atomic replace, flush-to-disk; exclusive process lock.</summary>
public sealed class StateStore : IDisposable
{
    private readonly string path;
    private readonly FileStream processLock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private RecoveryState state;
    public StateStore(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        path = Path.Combine(directory, "recovery.json");
        processLock = new(Path.Combine(directory, "process.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { state = Load(path); }
        catch { processLock.Dispose(); throw; }
    }

    private static RecoveryState Load(string file)
    {
        if (!File.Exists(file)) return new();
        try {
            var bytes = File.ReadAllBytes(file);
            using var document = JsonDocument.Parse(bytes);
            // Only adapt a legacy local cache. Live API and v2 journal validation stay strict.
            if (document.RootElement.TryGetProperty("configuration", out var cache)
                && cache.ValueKind == JsonValueKind.Object && cache.TryGetProperty("snapshot", out var snapshot)
                && snapshot.ValueKind == JsonValueKind.Object && snapshot.Number("schemaVersion") == 1) {
                var root = JsonNode.Parse(bytes)!;
                if (root["configuration"]?["snapshot"]?["settings"] is JsonObject settings) {
                    settings.TryAdd("trainingNotificationChannelId", "");
                    settings.TryAdd("promotionNotificationChannelId", "");
                }
                bytes = JsonSerializer.SerializeToUtf8Bytes(root);
            }
            var loaded = JsonSerializer.Deserialize<RecoveryState>(bytes, Wire.Json) ?? throw new InvalidDataException("Invalid journal");
            if (loaded.FormatVersion != 1) throw new InvalidDataException("Unsupported journal version");
            return loaded;
        } catch (Exception e) when (e is JsonException or InvalidOperationException) {
            throw new InvalidDataException("Invalid journal", e);
        }
    }

    public static string SelectDirectory(string root, Uri apiUrl, bool production)
    {
        var original = Load(Path.Combine(root, "recovery.json"));
        var localCache = Uri.TryCreate(original.Configuration?.Snapshot.Settings.WebsiteUrl, UriKind.Absolute, out var url) && url.IsLoopback;
        var separate = Path.Combine(root, "production");
        if (production) {
            if (apiUrl.IsLoopback) throw new ActionFailure("production_requires_remote_api");
            // Never silently replace a possible production recovery journal.
            if (File.Exists(Path.Combine(root, "recovery.json")) && !localCache)
                throw new ActionFailure("existing_journal_requires_review");
            Load(Path.Combine(separate, "recovery.json"));
            return separate;
        }
        if (!apiUrl.IsLoopback && (localCache || File.Exists(Path.Combine(separate, "recovery.json"))))
            throw new ActionFailure("use_production_state");
        if (apiUrl.IsLoopback && !localCache && original.Configuration != null)
            throw new ActionFailure("recovery_environment_mismatch");
        return root;
    }
    public async Task<RecoveryState> Read(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct); try { return JsonSerializer.Deserialize<RecoveryState>(JsonSerializer.SerializeToUtf8Bytes(state, Wire.Json), Wire.Json)!; } finally { gate.Release(); }
    }
    public async Task Change(Action<RecoveryState> update, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var next = JsonSerializer.Deserialize<RecoveryState>(JsonSerializer.SerializeToUtf8Bytes(state, Wire.Json), Wire.Json)!;
            update(next);
            var evidenceBytes = next.Work.Values.Where(w => w.Kind == "evidence" && w.Phase == "pending").Sum(w => (long)System.Text.Encoding.UTF8.GetByteCount(w.Payload.GetRawText()));
            if (evidenceBytes > 64 * 1024 * 1024) throw new ActionFailure("evidence_queue_full");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Wire.Json);
            var temporary = path + ".new";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                file.Write(bytes); file.Flush(true);
            }
            File.Move(temporary, path, true);
            state = next;
        }
        finally { gate.Release(); }
    }
    public Task Put(JournalEntry entry, CancellationToken ct = default) => Change(s => s.Work[entry.Id] = entry, ct);
    public void Dispose() { processLock.Dispose(); gate.Dispose(); }
}
public sealed class ActionFailure(string code, bool retryable = false, TimeSpan? wait = null, bool uncertain = false) : Exception(code)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public TimeSpan? Wait { get; } = wait;
    public bool Uncertain { get; } = uncertain;
}
public static class RetryPolicy
{
    public static TimeSpan Delay(DiscordSettings settings, int failureIndex, TimeSpan? serviceWait, double jitterFraction)
    {
        var delays = settings.RetryDelays.Split(',').Select(int.Parse).ToArray();
        var configured = TimeSpan.FromSeconds(delays[Math.Clamp(failureIndex, 0, 4)] + Math.Clamp(jitterFraction, 0, 1) * settings.RetryJitterSeconds);
        return serviceWait > configured ? serviceWait.Value : configured;
    }
}
