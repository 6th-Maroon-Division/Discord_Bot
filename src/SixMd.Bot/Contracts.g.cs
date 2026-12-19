#nullable enable
// Generated from contracts/openapi.yaml by tools/generate_contracts.py.
using System.Text.Json;
using System.Text.Json.Serialization;
namespace SixMd.Bot;
public sealed record DiscordSettings {
    [JsonRequired] [JsonPropertyName("guildId")] public string GuildId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("websiteUrl")] public string WebsiteUrl { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("defaultRoleIds")] public string[] DefaultRoleIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("joinRetryFirstSeconds")] public int JoinRetryFirstSeconds { get; init; } = 10;
    [JsonRequired] [JsonPropertyName("joinRetrySecondSeconds")] public int JoinRetrySecondSeconds { get; init; } = 30;
    [JsonRequired] [JsonPropertyName("welcomeEnabled")] public bool WelcomeEnabled { get; init; }
    [JsonRequired] [JsonPropertyName("welcomeReturning")] public bool WelcomeReturning { get; init; }
    [JsonRequired] [JsonPropertyName("welcomeChannelId")] public string WelcomeChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("recruiterRoleId")] public string RecruiterRoleId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("recruitLobbyId")] public string RecruitLobbyId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("rulesChannelId")] public string RulesChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("guidebookUrl")] public string GuidebookUrl { get; init; } = null!;
    [JsonPropertyName("welcomeThumbnailUrl")] public string WelcomeThumbnailUrl { get; init; } = "";
    [JsonPropertyName("welcomeBannerUrl")] public string WelcomeBannerUrl { get; init; } = "";
    [JsonRequired] [JsonPropertyName("welcomeTemplate")] public string WelcomeTemplate { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("announcementsEnabled")] public bool AnnouncementsEnabled { get; init; }
    [JsonRequired] [JsonPropertyName("trainingNotificationChannelId")] public string TrainingNotificationChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("promotionNotificationChannelId")] public string PromotionNotificationChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("announcementChannelId")] public string AnnouncementChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("allowEveryoneMention")] public bool AllowEveryoneMention { get; init; }
    [JsonRequired] [JsonPropertyName("mentionRoleIds")] public string[] MentionRoleIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("announcementTemplate")] public string AnnouncementTemplate { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("signupEnabled")] public bool SignupEnabled { get; init; }
    [JsonRequired] [JsonPropertyName("availabilityEnabled")] public bool AvailabilityEnabled { get; init; }
    [JsonRequired] [JsonPropertyName("updateBatchSeconds")] public int UpdateBatchSeconds { get; init; } = 5;
    [JsonRequired] [JsonPropertyName("availableColor")] public string AvailableColor { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("partialColor")] public string PartialColor { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("fullColor")] public string FullColor { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("honeypotEnabled")] public bool HoneypotEnabled { get; init; }
    [JsonRequired] [JsonPropertyName("honeypotChannelId")] public string HoneypotChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("membershipRoleIds")] public string[] MembershipRoleIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("exemptRoleIds")] public string[] ExemptRoleIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("exemptUserIds")] public string[] ExemptUserIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("timeoutHours")] public int TimeoutHours { get; init; } = 24;
    [JsonRequired] [JsonPropertyName("staffLogChannelId")] public string StaffLogChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("nicknameSync")] public bool NicknameSync { get; init; }
    [JsonRequired] [JsonPropertyName("rankRoleSync")] public bool RankRoleSync { get; init; }
    [JsonRequired] [JsonPropertyName("nicknameFormat")] public string NicknameFormat { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("syncExemptUserIds")] public string[] SyncExemptUserIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("pollSeconds")] public int PollSeconds { get; init; } = 60;
    [JsonRequired] [JsonPropertyName("freshnessSeconds")] public int FreshnessSeconds { get; init; } = 900;
    [JsonRequired] [JsonPropertyName("heartbeatSeconds")] public int HeartbeatSeconds { get; init; } = 60;
    [JsonRequired] [JsonPropertyName("reconcileSeconds")] public int ReconcileSeconds { get; init; } = 3600;
    [JsonRequired] [JsonPropertyName("requestTimeoutSeconds")] public int RequestTimeoutSeconds { get; init; } = 30;
    [JsonRequired] [JsonPropertyName("retryDelays")] public string RetryDelays { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("retryJitterSeconds")] public int RetryJitterSeconds { get; init; } = 2;
    [JsonRequired] [JsonPropertyName("menus")] public JsonElement[] Menus { get; init; } = null!;
}
public sealed record DiscordConfig {
    [JsonRequired] [JsonPropertyName("revision")] public int Revision { get; init; }
    [JsonRequired] [JsonPropertyName("appliedRevision")] public int AppliedRevision { get; init; }
    [JsonRequired] [JsonPropertyName("settings")] public DiscordSettings Settings { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
    [JsonPropertyName("retention")] public DiscordRetention Retention { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("metadata")] public JsonElement? Metadata { get; init; }
    [JsonRequired] [JsonPropertyName("lastSeenAt")] public string? LastSeenAt { get; init; }
    [JsonRequired] [JsonPropertyName("health")] public string Health { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("botVersion")] public string? BotVersion { get; init; }
    [JsonRequired] [JsonPropertyName("updatedAt")] public string? UpdatedAt { get; init; }
    [JsonRequired] [JsonPropertyName("metadataObservedAt")] public string? MetadataObservedAt { get; init; }
    [JsonRequired] [JsonPropertyName("diagnosticsReportedAt")] public string? DiagnosticsReportedAt { get; init; }
    [JsonRequired] [JsonPropertyName("diagnostics")] public JsonElement? Diagnostics { get; init; }
}
public sealed record DiscordClaimedCommand {
    [JsonRequired] [JsonPropertyName("id")] public int Id { get; init; }
    [JsonRequired] [JsonPropertyName("kind")] public string Kind { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("status")] public string Status { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("generation")] public int Generation { get; init; }
    [JsonRequired] [JsonPropertyName("errorCode")] public string? ErrorCode { get; init; }
    [JsonRequired] [JsonPropertyName("result")] public JsonElement? Result { get; init; }
    [JsonRequired] [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("updatedAt")] public string UpdatedAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("payload")] public JsonElement Payload { get; init; }
    [JsonRequired] [JsonPropertyName("requestKey")] public string RequestKey { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("claimToken")] public string ClaimToken { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("leaseUntil")] public string LeaseUntil { get; init; } = null!;
}
public sealed record DiscordMember {
    [JsonRequired] [JsonPropertyName("id")] public int Id { get; init; }
    [JsonRequired] [JsonPropertyName("userId")] public int UserId { get; init; }
    [JsonRequired] [JsonPropertyName("discordId")] public string DiscordId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("username")] public string? Username { get; init; }
    [JsonRequired] [JsonPropertyName("nameRevision")] public int NameRevision { get; init; }
    [JsonRequired] [JsonPropertyName("userRank")] public JsonElement? UserRank { get; init; }
}
public sealed record DiscordCase {
    [JsonRequired] [JsonPropertyName("id")] public int Id { get; init; }
    [JsonRequired] [JsonPropertyName("triggerId")] public string TriggerId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("guildId")] public string GuildId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("memberId")] public string MemberId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("roleIds")] public string[] RoleIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("configRevision")] public int ConfigRevision { get; init; }
    [JsonRequired] [JsonPropertyName("configSnapshot")] public DiscordSettings ConfigSnapshot { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("action")] public string Action { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("status")] public string Status { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("occurredAt")] public string OccurredAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("timeoutUntil")] public string? TimeoutUntil { get; init; }
    [JsonRequired] [JsonPropertyName("releasedAt")] public string? ReleasedAt { get; init; }
    [JsonRequired] [JsonPropertyName("cleanup")] public JsonElement? Cleanup { get; init; }
    [JsonRequired] [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("updatedAt")] public string UpdatedAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("releaseRequestedAt")] public string? ReleaseRequestedAt { get; init; }
    [JsonRequired] [JsonPropertyName("executionVersion")] public int ExecutionVersion { get; init; } = 1;
    [JsonRequired] [JsonPropertyName("executionPending")] public bool ExecutionPending { get; init; }
}
public sealed record DiscordBulkRoleAction {
    [JsonRequired] [JsonPropertyName("id")] public int Id { get; init; }
    [JsonRequired] [JsonPropertyName("requestKey")] public string RequestKey { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("action")] public string Action { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("guildId")] public string GuildId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("configRevision")] public int ConfigRevision { get; init; }
    [JsonRequired] [JsonPropertyName("roleIds")] public string[] RoleIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("requestedBy")] public int RequestedBy { get; init; }
    [JsonRequired] [JsonPropertyName("previewCommandId")] public int PreviewCommandId { get; init; }
    [JsonRequired] [JsonPropertyName("executeCommandId")] public JsonElement? ExecuteCommandId { get; init; }
    [JsonRequired] [JsonPropertyName("status")] public string Status { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("nextPage")] public int NextPage { get; init; }
    [JsonRequired] [JsonPropertyName("memberCount")] public int MemberCount { get; init; }
    [JsonRequired] [JsonPropertyName("version")] public int Version { get; init; }
    [JsonRequired] [JsonPropertyName("expiresAt")] public string ExpiresAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("updatedAt")] public string UpdatedAt { get; init; } = null!;
}
public sealed record DiscordBulkRolePage {
    [JsonRequired] [JsonPropertyName("id")] public int Id { get; init; }
    [JsonRequired] [JsonPropertyName("actionId")] public int ActionId { get; init; }
    [JsonRequired] [JsonPropertyName("page")] public int Page { get; init; }
    [JsonRequired] [JsonPropertyName("memberIds")] public string[] MemberIds { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("final")] public bool Final { get; init; }
    [JsonRequired] [JsonPropertyName("outcomes")] public JsonElement? Outcomes { get; init; }
}
public sealed record DiscordAnnouncementReference {
    [JsonRequired] [JsonPropertyName("id")] public int Id { get; init; }
    [JsonRequired] [JsonPropertyName("orbatId")] public int OrbatId { get; init; }
    [JsonRequired] [JsonPropertyName("channelId")] public string ChannelId { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("mention")] public string Mention { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("missionText")] public string MissionText { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("messageId")] public string? MessageId { get; init; }
    [JsonRequired] [JsonPropertyName("updatedAt")] public string UpdatedAt { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("renderedRevision")] public JsonElement? RenderedRevision { get; init; }
    [JsonRequired] [JsonPropertyName("lastRenderedAt")] public string? LastRenderedAt { get; init; }
    [JsonRequired] [JsonPropertyName("missingAt")] public string? MissingAt { get; init; }
}
public sealed record DiscordRetention {
    [JsonRequired] [JsonPropertyName("mode")] public string Mode { get; init; } = null!;
    [JsonRequired] [JsonPropertyName("days")] public int? Days { get; init; }
}
