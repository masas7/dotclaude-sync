using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotClaudeSync.Core.Api;

// Hand-written DTOs for the schemas in api/openapi.yaml (camelCase JSON).
// Auth, device registration, clone report (API-REPO01) and upload (API-SYNC02) are here for now.

/// <summary>JSON settings shared by every API call.</summary>
public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Enums are sent by name, exactly as in the definition (e.g. "Windows").
        Converters = { new JsonStringEnumConverter() },

        // File contents go as they are (non-ASCII is not turned into \uXXXX, which would double the size
        // of Japanese text). The body is JSON for the API, never embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>OsType.</summary>
public enum OsType
{
    Windows,
    Linux,
}

/// <summary>LoginRequest (API-AUTH01).</summary>
public sealed record LoginRequest(string User, string Password)
{
    public override string ToString() => $"LoginRequest {{ User = {User} }}";
}

/// <summary>RefreshRequest (API-AUTH02).</summary>
public sealed record RefreshRequest(string SessionId, string RefreshToken)
{
    public override string ToString() => "RefreshRequest { }";
}

/// <summary>LogoutRequest (API-AUTH03).</summary>
public sealed record LogoutRequest(string SessionId, string RefreshToken)
{
    public override string ToString() => "LogoutRequest { }";
}

/// <summary>TokenResponse (API-AUTH01, API-AUTH02).</summary>
public sealed record TokenResponse(
    string AccessToken,
    long ExpiresInSeconds,
    string RefreshToken,
    long RefreshTokenExpiresInSeconds,
    string SessionId)
{
    public override string ToString() =>
        $"TokenResponse {{ ExpiresInSeconds = {ExpiresInSeconds}, RefreshTokenExpiresInSeconds = {RefreshTokenExpiresInSeconds} }}";
}

/// <summary>DeviceInfo: what the agent tells the server about this machine.</summary>
public sealed record DeviceInfo(string DeviceName, OsType OsType, string AgentVersion);

/// <summary>DeviceRegisterRequest (API-DEV04).</summary>
public sealed record DeviceRegisterRequest(
    string DeviceName,
    OsType OsType,
    string AgentVersion,
    string SessionId,
    // Always written, as null for a first registration (the definition allows null).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? DeviceId);

/// <summary>Device.</summary>
public sealed record Device(
    string DeviceId,
    string DeviceName,
    OsType OsType,
    string AgentVersion,
    DateTimeOffset LastSeenAt,
    bool IsCurrent,
    string RowVersion);

/// <summary>Problem (RFC 7807).</summary>
public sealed record Problem(
    string? Type = null,
    string? Title = null,
    int? Status = null,
    string? Detail = null,
    string? Instance = null,
    IReadOnlyDictionary<string, string[]>? Errors = null);

/// <summary>CloneKind as the API knows it (submodules are never sent).</summary>
public enum ApiCloneKind
{
    Clone,
    Worktree,
}

/// <summary>SyncScope.</summary>
public enum ApiSyncScope
{
    UserGlobal,
    ProjectMemory,
    ProjectLocal,
}

/// <summary>CloneReportItem (API-REPO01).</summary>
public sealed record CloneReportItem(
    string CanonicalUrl,
    string DisplayUrl,
    string LocalPath,
    string MemoryFolderName,
    ApiCloneKind CloneKind);

/// <summary>ClonesReport (API-REPO01).</summary>
public sealed record ClonesReport(IReadOnlyList<CloneReportItem> Clones);

/// <summary>One item of ClonesReportResult.</summary>
public sealed record ReportedClone(string LocalPath, string RepositoryId, string DeviceRepositoryId);

/// <summary>ClonesReportResult (API-REPO01).</summary>
public sealed record ClonesReportResult(IReadOnlyList<ReportedClone> Clones);

/// <summary>FileContent. Only text is sent for now.</summary>
public sealed record FileContent(
    string ContentHash,
    long ContentSize,
    bool IsText,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BinaryBase64 = null)
{
    public override string ToString() => $"FileContent {{ ContentHash = {ContentHash}, ContentSize = {ContentSize} }}";
}

/// <summary>UploadItem (API-SYNC02).</summary>
public sealed record UploadItem(
    string ClientRef,
    ApiSyncScope SyncScope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? RepositoryId,
    string RelativePath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? DeviceRepositoryId,
    int BaseVersionNo,
    bool IsTombstone,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] FileContent? Content);

/// <summary>UploadRequest (API-SYNC02). At most <see cref="MaxItems"/> items.</summary>
public sealed record UploadRequest(IReadOnlyList<UploadItem> Items)
{
    public const int MaxItems = 500;
}

/// <summary>UploadResult.outcome.</summary>
public enum UploadOutcome
{
    Accepted,
    Identical,
    Conflict,
}

/// <summary>UploadResult (API-SYNC02).</summary>
public sealed record UploadResult(
    string ClientRef,
    UploadOutcome Outcome,
    string SyncFileId,
    int CurrentVersionNo,
    int? VersionNo = null,
    long? ChangeSeq = null,
    string? ConflictId = null);

/// <summary>UploadResponse (API-SYNC02).</summary>
public sealed record UploadResponse(IReadOnlyList<UploadResult> Results);
