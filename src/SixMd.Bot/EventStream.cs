using System.Net.Http.Headers;
using System.Text.Json;
namespace SixMd.Bot;
/// <summary>Optional SSE transport. Production defaults to durable JSON polling; both feed the same inbox.</summary>
public sealed class EventStream(HttpClient http, Bootstrap bootstrap)
{
    public async IAsyncEnumerable<DomainEvent> Read(string aggregate, string cursor, string? lastEventId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!EventPoller.Aggregates.Contains(aggregate) || !long.TryParse(cursor, out var parsed) || parsed < 0 || parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) != cursor || lastEventId != null && lastEventId != cursor) throw new ArgumentException("SSE Last-Event-ID and cursor must agree");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(bootstrap.ApiUrl, $"events?aggregate={aggregate}&cursor={cursor}&limit=100"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bootstrap.ApiKey);
        request.Headers.Accept.Add(new("text/event-stream")); request.Headers.Add("Last-Event-ID", cursor);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new ApiFailure((int)response.StatusCode, "sse_handshake_failed", response.Headers.TryGetValues("X-Request-Id", out var values) ? values.FirstOrDefault() : null, response.Headers.RetryAfter?.Delta);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new ApiFailure(502, "invalid_sse_content_type", null);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        string? id = null, type = null; var data = new System.Text.StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line) {
            if (line.Length > 65536 || data.Length > 1_000_000) throw new ApiFailure(502, "sse_frame_too_large", null);
            if (line.Length == 0) {
                if (data.Length > 0) {
                    var root = JsonSerializer.Deserialize<JsonElement>(data.ToString());
                    var ev = root.GetProperty("data").Deserialize<DomainEvent>(Wire.Json)!;
                    if (ev.Id != id || ev.Type != type || !long.TryParse(ev.Id, out var eventId) || eventId <= parsed || eventId.ToString(System.Globalization.CultureInfo.InvariantCulture) != ev.Id) throw new ApiFailure(502, "invalid_sse_frame", null);
                    parsed = eventId; yield return ev;
                }
                id = null; type = null; data.Clear(); continue;
            }
            if (line.StartsWith(':')) continue;
            var separator = line.IndexOf(':'); if (separator < 0) continue;
            var value = line[(separator + 1)..].TrimStart(' ');
            switch (line[..separator]) { case "id": id = value; break; case "event": type = value; break; case "data": data.AppendLine(value); break; }
        }
    }
    public static Task Commit(StateStore store, string aggregate, DomainEvent ev, CancellationToken ct) => store.Change(s => {
        var key = "event:" + aggregate + ":" + ev.Id;
        if (!s.Work.ContainsKey(key)) s.Work[key] = new(key, "invalidation." + aggregate, Wire.Element(ev));
        s.Cursors[aggregate] = ev.Id;
    }, ct);
}
