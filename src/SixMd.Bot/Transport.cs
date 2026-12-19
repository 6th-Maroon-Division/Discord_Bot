using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SixMd.Bot;

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Json);
    public static string Text(this JsonElement e, string key, string fallback = "") => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
    public static int Number(this JsonElement e, string key, int fallback = 0) => e.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : fallback;
    public static bool Flag(this JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
    public static JsonElement[] Items(this JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToArray() : [];
}
public sealed record Bootstrap(Uri ApiUrl, string ApiKey, string DiscordToken, string AlertUserId)
{
    public static Bootstrap Load(string? envPath = null, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var local = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(["PLATFORM_API_URL", "PLATFORM_API_KEY", "DISCORD_BOT_TOKEN", "DISCORD_OUTAGE_ALERT_USER_ID"], StringComparer.Ordinal);
        var path = envPath ?? Path.Combine(Directory.GetCurrentDirectory(), ".env");
        if (File.Exists(path)) foreach (var raw in File.ReadLines(path)) {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var separator = line.IndexOf('=');
            if (separator < 0) continue;
            var key = line[..separator].Trim();
            if (!allowed.Contains(key)) continue;
            var value = line[(separator + 1)..].Trim();
            if (value.StartsWith('\"') || value.StartsWith('\'')) {
                if (value.Length < 2 || value[^1] != value[0]) throw new BootstrapFailure("bootstrap_invalid_quoting", key);
                value = value[1..^1];
            } else {
                var comment = value.IndexOf(" #", StringComparison.Ordinal);
                if (comment >= 0) value = value[..comment].TrimEnd();
            }
            local[key] = value;
        }
        string Required(string key) => (environment(key) ?? local.GetValueOrDefault(key)) is { Length: > 0 } value ? value : throw new BootstrapFailure("bootstrap_missing_value", key);
        if (!Uri.TryCreate(Required("PLATFORM_API_URL").TrimEnd('/') + "/", UriKind.Absolute, out var url)) throw new BootstrapFailure("bootstrap_invalid_url", "PLATFORM_API_URL");
        if (url.Scheme != "https" && !(url.Scheme == "http" && url.IsLoopback) || url.UserInfo.Length != 0 || url.Query.Length != 0 || !url.AbsolutePath.EndsWith("/api/")) throw new BootstrapFailure("bootstrap_invalid_url", "PLATFORM_API_URL");
        var recipient = Required("DISCORD_OUTAGE_ALERT_USER_ID");
        if (!Regex.IsMatch(recipient, "^[0-9]{17,20}$") || !ulong.TryParse(recipient, out _)) throw new BootstrapFailure("bootstrap_invalid_user_id", "DISCORD_OUTAGE_ALERT_USER_ID");
        return new(url, Required("PLATFORM_API_KEY"), Required("DISCORD_BOT_TOKEN"), recipient);
    }
    public override string ToString() => "Bootstrap [credentials redacted]";
}
public sealed record ApiMeta(string? NextCursor = null, string? ResumeCursor = null, int? Limit = null);
public sealed record ApiPage<T>(T Data, ApiMeta Meta);
public sealed class ApiFailure(int status, string code, string? correlationId, TimeSpan? retryAfter = null) : Exception($"Website request failed ({status}, {code})")
{
    public int Status { get; } = status;
    public string Code { get; } = Regex.IsMatch(code, "^[a-z_0-9.-]{1,80}$") ? code : "website_error";
    public string? CorrelationId { get; } = correlationId;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool Retryable => Code != "contract_incompatible" && (Status is 408 or 429 || Status >= 500 || Status == 0);
}
public interface IWebsite
{
    Task<ApiPage<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? idempotencyKey = null);
}
public sealed class WebsiteClient(HttpClient http, Bootstrap bootstrap) : IWebsite
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30); // bootstrap fallback, replaced by website snapshot
    public async Task<ApiPage<T>> Send<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? idempotencyKey = null)
    {
        if (path.StartsWith('/') || path.Contains("://") || path.Contains("..")) throw new ArgumentException("Contract paths must be relative to /api");
        using var request = new HttpRequestMessage(method, new Uri(bootstrap.ApiUrl, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bootstrap.ApiKey);
        request.Headers.Accept.Add(new("application/json"));
        request.Headers.Add("X-Request-Id", Guid.NewGuid().ToString());
        if (idempotencyKey != null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body, Wire.Json), System.Text.Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var correlation = response.Headers.TryGetValues("X-Request-Id", out var values) ? values.FirstOrDefault() : null;
            if (correlation != null && (!Regex.IsMatch(correlation, "^[a-zA-Z0-9_-]{1,100}$") || correlation.Contains(bootstrap.ApiKey, StringComparison.Ordinal) || correlation.Contains(bootstrap.DiscordToken, StringComparison.Ordinal))) correlation = null;
            // Never log the response: errors and success bodies may contain privileged material.
            if (response.Content.Headers.ContentLength > 16_000_000) throw new ApiFailure(502, "response_too_large", correlation);
            await using var content = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var bounded = new MemoryStream(); var buffer = new byte[65536];
            while (true) { var count = await content.ReadAsync(buffer, timeout.Token); if (count == 0) break; if (bounded.Length + count > 16_000_000) throw new ApiFailure(502, "response_too_large", correlation); await bounded.WriteAsync(buffer.AsMemory(0, count), timeout.Token); }
            var bytes = bounded.ToArray();
            JsonElement root;
            try { root = JsonSerializer.Deserialize<JsonElement>(bytes, Wire.Json); }
            catch (JsonException) { throw new ApiFailure((int)response.StatusCode, "invalid_envelope", correlation); }
            if (!response.IsSuccessStatusCode)
            {
                var code = root.TryGetProperty("error", out var error) ? error.Text("code", "website_error") : "invalid_envelope";
                var wait = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
                throw new ApiFailure((int)response.StatusCode, code, correlation, wait > TimeSpan.Zero ? wait : null);
            }
            if (!root.TryGetProperty("data", out var data) || !root.TryGetProperty("meta", out var meta)) throw new ApiFailure(502, "invalid_envelope", correlation);
            try { return new(data.Deserialize<T>(new JsonSerializerOptions(Wire.Json) { RespectNullableAnnotations = true })!, meta.Deserialize<ApiMeta>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new()); }
            catch (JsonException) { throw new ApiFailure(502, "contract_incompatible", correlation); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ApiFailure(0, "website_timeout", null); }
        catch (HttpRequestException) { throw new ApiFailure(0, "website_unreachable", null); }
    }
}
public static class WebsiteExtensions
{
    public static async Task<T> Get<T>(this IWebsite w, string path, CancellationToken ct) => (await w.Send<T>(HttpMethod.Get, path, null, ct)).Data;
    public static async Task<T> Post<T>(this IWebsite w, string path, object body, CancellationToken ct) => (await w.Send<T>(HttpMethod.Post, path, body, ct)).Data;
    public static async Task<T> Patch<T>(this IWebsite w, string path, object body, CancellationToken ct) => (await w.Send<T>(HttpMethod.Patch, path, body, ct)).Data;
    public static async Task<List<T>> All<T>(this IWebsite w, string path, CancellationToken ct)
    {
        var result = new List<T>(); string? cursor = null;
        do {
            var page = await w.Send<T[]>(HttpMethod.Get, path + (path.Contains('?') ? "&" : "?") + "limit=100" + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), null, ct);
            result.AddRange(page.Data); if (page.Meta.NextCursor == cursor && cursor != null) throw new ApiFailure(502, "nonadvancing_cursor", null); cursor = page.Meta.NextCursor;
        } while (cursor != null);
        return result;
    }
}
