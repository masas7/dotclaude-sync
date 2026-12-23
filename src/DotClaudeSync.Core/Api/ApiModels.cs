using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotClaudeSync.Core.Api;

// Hand-written DTOs for the schemas in api/openapi.yaml (camelCase JSON).
// Only the auth and device-registration parts are here for now.

/// <summary>JSON settings shared by every API call.</summary>
public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Enums are sent by name, exactly as in the definition (e.g. "Windows").
        Converters = { new JsonStringEnumConverter() },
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
