using System.Net;
using System.Text.RegularExpressions;
using Discord.Net;
namespace SixMd.Bot;
public sealed class BootstrapFailure(string code, string field) : InvalidOperationException(code)
{
    public string Code { get; } = code;
    public string Field { get; } = field;
}
public sealed record Diagnostic(string Status, string Code, string? ResourceId = null, string? Field = null);
public static class Diagnostics
{
    private static string? Safe(string? value) => value != null && Regex.IsMatch(value, "^[a-zA-Z0-9_.:-]{1,100}$") ? value : null;
    public static void Write(TextWriter output, string stage, Diagnostic result) => output.WriteLine(Wire.Element(new {
        timestamp = DateTimeOffset.UtcNow, stage = Safe(stage) ?? "unknown", status = Safe(result.Status) ?? "error", code = Safe(result.Code) ?? "unknown_error", resourceId = Safe(result.ResourceId), field = Safe(result.Field)
    }).GetRawText());
    public static Diagnostic Failure(Exception error) => error switch {
        BootstrapFailure b => new("error", b.Code, Field: b.Field),
        ApiFailure { Status: 401 } => new("error", "website_authentication_failed"),
        ApiFailure { Status: 403 } => new("error", "website_permission_denied"),
        ApiFailure api => new("error", api.Code.StartsWith("website_", StringComparison.Ordinal) ? api.Code : "website_" + api.Code),
        ActionFailure action => new("error", action.Code),
        WebSocketClosedException { CloseCode: 4014 } => new("error", "discord_privileged_intents_denied"),
        WebSocketClosedException { CloseCode: 4013 } => new("error", "discord_intents_invalid"),
        HttpException { HttpCode: HttpStatusCode.Unauthorized } => new("error", "discord_authentication_failed"),
        HttpException { HttpCode: HttpStatusCode.Forbidden } => new("error", "discord_permission_denied"),
        HttpException => new("error", "discord_http_error"),
        OperationCanceledException or TimeoutException => new("error", "operation_timeout_or_cancelled"),
        UnauthorizedAccessException => new("error", "local_access_denied"),
        InvalidDataException => new("error", "local_state_invalid"),
        IOException => new("error", "local_io_failure"),
        HttpRequestException => new("error", "network_unreachable"),
        _ => new("error", "unexpected_failure")
    };
}
