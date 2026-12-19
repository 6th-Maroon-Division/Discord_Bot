using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
namespace SixMd.Bot;
public sealed record TimeoutDispatch(DateTimeOffset AppliedAt, DateTimeOffset TimeoutUntil);
/// <summary>Timeout writes use explicit REST dispatch: a 429 never queues a precomputed expiry inside the SDK.</summary>
public sealed class DiscordTimeoutTransport(HttpClient http, string token, TimeProvider clock)
{
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public async Task<TimeoutDispatch> Apply(string guild, string member, TimeSpan duration, Func<TimeoutDispatch, Task> beforeDispatch, CancellationToken ct)
    {
        if (duration < TimeSpan.FromHours(24) || duration > TimeSpan.FromHours(672)) throw new ActionFailure("timeout_duration_invalid");
        var appliedAt = clock.GetUtcNow(); var dispatch = new TimeoutDispatch(appliedAt, appliedAt + duration);
        await beforeDispatch(dispatch); ct.ThrowIfCancellationRequested();
        await Write(guild, member, dispatch.TimeoutUntil, ct);
        return dispatch;
    }
    public async Task Write(string guild, string member, DateTimeOffset? until, CancellationToken ct)
    {
        if (!ulong.TryParse(guild, out _) || !ulong.TryParse(member, out _)) throw new ActionFailure("invalid_snowflake");
        using var request = new HttpRequestMessage(HttpMethod.Patch, new Uri($"https://discord.com/api/v10/guilds/{guild}/members/{member}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
        request.Content = new StringContent(JsonSerializer.Serialize(new { communication_disabled_until = until }, Wire.Json), System.Text.Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(RequestTimeout);
        try {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero;
                // Discord's documented JSON retry_after is seconds, including fractional values.
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = new byte[4097]; var count = 0;
                while (count < buffer.Length) { var read = await stream.ReadAsync(buffer.AsMemory(count), timeout.Token); if (read == 0) break; count += read; }
                if (count > 4096) throw new ActionFailure("discord_rate_limit_invalid");
                try { var error = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, count)); if (error.TryGetProperty("retry_after", out var retry) && retry.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0) { var bodyWait = TimeSpan.FromSeconds(seconds); if (bodyWait > wait) wait = bodyWait; } }
                catch (JsonException) { if (wait <= TimeSpan.Zero) throw new ActionFailure("discord_rate_limit_invalid"); }
                if (wait <= TimeSpan.Zero) throw new ActionFailure("discord_rate_limit_invalid");
                throw new ActionFailure("discord_rate_limit", true, wait);
            }
            if (!response.IsSuccessStatusCode) throw new ActionFailure(response.StatusCode switch { HttpStatusCode.Forbidden => "permission_denied", HttpStatusCode.Unauthorized => "discord_authentication_failed", HttpStatusCode.NotFound => "member_missing", HttpStatusCode.BadRequest => "discord_validation_failed", _ => "discord_http_error" }, (int)response.StatusCode >= 500, uncertain: (int)response.StatusCode >= 500);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ActionFailure("discord_timeout", true, uncertain: true); }
        catch (HttpRequestException) { throw new ActionFailure("discord_unreachable", true, uncertain: true); }
        catch (IOException) { throw new ActionFailure("discord_unreachable", true, uncertain: true); }
    }
}
