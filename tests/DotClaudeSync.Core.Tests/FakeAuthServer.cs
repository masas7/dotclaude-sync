using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DotClaudeSync.Core.Tests;

/// <summary>A request as the fake server saw it.</summary>
internal sealed record RecordedRequest(HttpMethod Method, string Path, string? Authorization, string? DeviceId, string Body)
{
    public JsonNode? Json => string.IsNullOrEmpty(Body) ? null : JsonNode.Parse(Body);
}

/// <summary>
/// An in-process stand-in for the auth and device parts of the server, with the rules from the API
/// definition: refresh tokens rotate, reusing an old one revokes the whole session, logout revokes it too.
/// Also serves <c>GET /ping</c> (test only) to exercise authorized calls.
/// </summary>
internal sealed class FakeAuthServer(TimeProvider time) : HttpMessageHandler
{
    public const string BaseUrl = "https://sync.example.com/api/v1/";
    private const string Prefix = "/api/v1/";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Session> _sessions = [];
    private readonly Dictionary<string, (string SessionId, DateTimeOffset ExpiresAt)> _accessTokens = [];
    private readonly HashSet<string> _devices = [];
    private int _counter;

    public string User { get; set; } = "example-user";

    public string Password { get; set; } = "example-password";

    public TimeSpan AccessLifetime { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan RefreshLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Delay inside the refresh handler, to make concurrent callers overlap.</summary>
    public TimeSpan RefreshDelay { get; set; }

    /// <summary>When it returns a response, that response is used instead of the normal handling.</summary>
    public Func<RecordedRequest, HttpResponseMessage?>? Override { get; set; }

    public List<RecordedRequest> Requests { get; } = [];

    public int Count(string path)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Path == path);
        }
    }

    public void AddDevice(string deviceId)
    {
        lock (_gate)
        {
            _devices.Add(deviceId);
        }
    }

    /// <summary>Makes one access token invalid before its expiry (as after a server restart or key change).</summary>
    public void RejectAccessToken(string token)
    {
        lock (_gate)
        {
            _accessTokens.Remove(token);
        }
    }

    public void RevokeAllSessions()
    {
        lock (_gate)
        {
            foreach (var s in _sessions.Values)
            {
                s.Revoked = true;
            }
        }
    }

    public bool IsRevoked(string sessionId)
    {
        lock (_gate)
        {
            return _sessions[sessionId].Revoked;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        Assert.StartsWith(Prefix, path);
        path = path[Prefix.Length..];

        var recorded = new RecordedRequest(
            request.Method,
            path,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Device-Id", out var ids) ? ids.Single() : null,
            body);
        lock (_gate)
        {
            Requests.Add(recorded);
        }

        if (Override?.Invoke(recorded) is { } overridden)
        {
            return overridden;
        }

        var json = recorded.Json;
        switch (request.Method.Method, path)
        {
            case ("POST", "auth/login"):
                if ((string?)json?["user"] != User || (string?)json?["password"] != Password)
                {
                    return Problem(HttpStatusCode.Unauthorized, "Unauthorized", "Wrong user or password.");
                }

                lock (_gate)
                {
                    var session = new Session($"session-{++_counter}");
                    _sessions[session.Id] = session;
                    return Tokens(session);
                }

            case ("POST", "auth/refresh"):
                if (RefreshDelay > TimeSpan.Zero)
                {
                    await Task.Delay(RefreshDelay, ct);
                }

                lock (_gate)
                {
                    if (!_sessions.TryGetValue((string?)json?["sessionId"] ?? string.Empty, out var session) || session.Revoked)
                    {
                        return Problem(HttpStatusCode.Unauthorized, "Unauthorized", "The session is not valid.");
                    }

                    var presented = (string?)json?["refreshToken"];
                    if (presented == session.RefreshToken && time.GetUtcNow() < session.RefreshExpiresAt)
                    {
                        session.Used.Add(presented);
                        return Tokens(session);
                    }

                    if (presented is not null && session.Used.Contains(presented))
                    {
                        // Reuse of a rotated token: assume it was stolen and revoke the whole session.
                        session.Revoked = true;
                    }

                    return Problem(HttpStatusCode.Unauthorized, "Unauthorized", "The refresh token is not valid.");
                }

            case ("POST", "auth/logout"):
                lock (_gate)
                {
                    if (Authorize(request) is not { } session)
                    {
                        return Problem(HttpStatusCode.Unauthorized, "Unauthorized", null);
                    }

                    session.Revoked = true;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

            case ("POST", "devices"):
                lock (_gate)
                {
                    if (Authorize(request) is null)
                    {
                        return Problem(HttpStatusCode.Unauthorized, "Unauthorized", null);
                    }

                    var deviceId = (string?)json?["deviceId"];
                    if (deviceId is null)
                    {
                        deviceId = Guid.NewGuid().ToString();
                        _devices.Add(deviceId);
                    }
                    else if (!_devices.Contains(deviceId))
                    {
                        return Problem(HttpStatusCode.NotFound, "Not Found", "No such device.");
                    }

                    return Json(new
                    {
                        deviceId,
                        deviceName = (string?)json?["deviceName"],
                        osType = (string?)json?["osType"],
                        agentVersion = (string?)json?["agentVersion"],
                        lastSeenAt = time.GetUtcNow(),
                        isCurrent = true,
                        rowVersion = Guid.NewGuid(),
                    });
                }

            case ("GET", "ping"):
                lock (_gate)
                {
                    if (Authorize(request) is null)
                    {
                        return Problem(HttpStatusCode.Unauthorized, "Unauthorized", null);
                    }

                    return Json(new { ok = true });
                }

            default:
                return Problem(HttpStatusCode.NotFound, "Not Found", $"No route {path}");
        }
    }

    private Session? Authorize(HttpRequestMessage request)
    {
        var auth = request.Headers.Authorization;
        if (auth?.Scheme != "Bearer" || auth.Parameter is null
            || !_accessTokens.TryGetValue(auth.Parameter, out var entry)
            || entry.ExpiresAt <= time.GetUtcNow())
        {
            return null;
        }

        var session = _sessions[entry.SessionId];
        return session.Revoked ? null : session;
    }

    private HttpResponseMessage Tokens(Session session)
    {
        var n = ++_counter;
        var access = $"access-{n}";
        session.RefreshToken = $"refresh-{n}";
        session.RefreshExpiresAt = time.GetUtcNow() + RefreshLifetime;
        _accessTokens[access] = (session.Id, time.GetUtcNow() + AccessLifetime);
        return Json(new
        {
            accessToken = access,
            expiresInSeconds = (long)AccessLifetime.TotalSeconds,
            refreshToken = session.RefreshToken,
            refreshTokenExpiresInSeconds = (long)RefreshLifetime.TotalSeconds,
            sessionId = session.Id,
        });
    }

    public static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
    };

    public static HttpResponseMessage Problem(HttpStatusCode status, string title, string? detail, object? errors = null)
    {
        var body = JsonSerializer.Serialize(new { type = "about:blank", title, status = (int)status, detail, errors });
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
        };
    }

    private sealed class Session(string id)
    {
        public string Id { get; } = id;

        public string RefreshToken { get; set; } = string.Empty;

        public DateTimeOffset RefreshExpiresAt { get; set; }

        public HashSet<string> Used { get; } = [];

        public bool Revoked { get; set; }
    }
}

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Runs only outside Windows.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Unix only";
        }
    }
}

/// <summary>Runs only on Windows.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows only";
        }
    }
}
