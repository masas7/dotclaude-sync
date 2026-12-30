using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DotClaudeSync.Core.Config;

namespace DotClaudeSync.Core.Api;

/// <summary>
/// Talks to the dotclaude-sync server (api/openapi.yaml).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Every call after login carries <c>Authorization: Bearer &lt;access token&gt;</c> and, once the
/// machine is registered, <c>X-Device-Id</c>.</item>
/// <item>The access token is refreshed shortly before it expires, and once more when a call returns 401
/// (the call is then retried once).</item>
/// <item>Refresh tokens rotate: the new one is saved before anything else happens. Only one refresh
/// runs at a time; callers that waited reuse its result.</item>
/// <item>When the server rejects the refresh token, the saved tokens are cleared and
/// <see cref="LoginRequiredException"/> is thrown.</item>
/// <item>Error responses become <see cref="ApiProblemException"/>.</item>
/// </list>
/// The instance is safe to use from several threads.
/// </remarks>
public sealed class DotClaudeSyncApiClient
{
    public const string DeviceIdHeader = "X-Device-Id";

    private readonly HttpClient _http;
    private readonly ITokenStore _store;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _stateGate = new();
    private StoredTokens? _tokens;
    private bool _loaded;

    /// <param name="http">Used as is; its <c>BaseAddress</c> is ignored.</param>
    /// <param name="baseUrl">API base URL, e.g. <c>https://sync.example.com/api/v1</c>.</param>
    /// <param name="store">Where the session is loaded from and saved to.</param>
    /// <param name="time">Clock (tests use a fake one).</param>
    public DotClaudeSyncApiClient(HttpClient http, Uri baseUrl, ITokenStore store, TimeProvider? time = null)
    {
        _http = http;
        _store = store;
        _time = time ?? TimeProvider.System;
        BaseUrl = NormalizeBaseUrl(baseUrl);
    }

    /// <summary>The API base URL, always ending with '/'.</summary>
    public Uri BaseUrl { get; }

    /// <summary>This machine's ID (sent as <c>X-Device-Id</c> when set).</summary>
    public string? DeviceId { get; set; }

    /// <summary>The access token is refreshed when it has less than this left.</summary>
    public TimeSpan RefreshBeforeExpiry { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Checks a user-supplied server URL and turns it into the form used as <see cref="BaseUrl"/>.</summary>
    public static bool TryParseBaseUrl(string? text, out Uri url)
    {
        url = null!;
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        url = NormalizeBaseUrl(parsed);
        return true;
    }

    /// <summary>True when there is a saved session (it may still be rejected by the server).</summary>
    public bool HasSession => CurrentTokens() is not null;

    // ---- auth --------------------------------------------------------------------------------

    /// <summary>API-AUTH01. Logs in and saves the session. The password is not kept.</summary>
    public async Task<TokenResponse> LoginAsync(string user, string password, CancellationToken ct = default)
    {
        using var request = NewRequest(HttpMethod.Post, "auth/login", new LoginRequest(user, password));
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var tokens = await ReadAsync<TokenResponse>(response, ct).ConfigureAwait(false);
        SetTokens(StoredTokens.From(tokens, _time.GetUtcNow()));
        return tokens;
    }

    /// <summary>
    /// API-DEV04. Registers this machine (or updates it when <see cref="DeviceId"/> is set) and binds the
    /// session to it. On success <see cref="DeviceId"/> holds the server's ID.
    /// </summary>
    public async Task<Device> RegisterDeviceAsync(DeviceInfo info, CancellationToken ct = default)
    {
        var sessionId = (CurrentTokens() ?? throw new LoginRequiredException("ログインしていません。")).SessionId;
        var body = new DeviceRegisterRequest(info.DeviceName, info.OsType, info.AgentVersion, sessionId, DeviceId);
        var device = await SendAsync<Device>(HttpMethod.Post, "devices", body, ct).ConfigureAwait(false);
        DeviceId = device.DeviceId;
        return device;
    }

    /// <summary>
    /// API-AUTH03. Revokes the session on the server, then clears the saved tokens. The tokens are
    /// cleared even when the server call fails (the exception is still thrown).
    /// </summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try
        {
            if (CurrentTokens() is null)
            {
                return;
            }

            // The body has to carry the refresh token that is current when the request is built,
            // which can change if the bearer token gets refreshed first.
            await SendAsync(
                HttpMethod.Post,
                "auth/logout",
                () => CurrentTokens() is { } t ? new LogoutRequest(t.SessionId, t.RefreshToken) : null,
                ct).ConfigureAwait(false);
        }
        finally
        {
            ClearTokens();
        }
    }

    /// <summary>
    /// API-AUTH02. Gets a new access token with the refresh token and saves the rotated pair.
    /// Normally called for you; public for tools and tests.
    /// </summary>
    public Task<StoredTokens> RefreshAsync(CancellationToken ct = default) =>
        RefreshAsync(CurrentTokens(), force: true, ct);

    // ---- sync --------------------------------------------------------------------------------

    /// <summary>API-REPO01. Sends every clone of this machine (the server replaces its list).</summary>
    public Task<ClonesReportResult> ReportClonesAsync(ClonesReport report, CancellationToken ct = default) =>
        SendAsync<ClonesReportResult>(HttpMethod.Put, "devices/me/clones", report, ct);

    /// <summary>API-SYNC02. Sends changed files; one result per item.</summary>
    public Task<UploadResponse> UploadVersionsAsync(UploadRequest request, CancellationToken ct = default) =>
        SendAsync<UploadResponse>(HttpMethod.Post, "files/versions", request, ct);

    // ---- generic authorized calls ------------------------------------------------------------

    /// <summary>Sends an authorized request and reads a JSON response.</summary>
    public async Task<TResponse> SendAsync<TResponse>(HttpMethod method, string path, object? body, CancellationToken ct = default)
    {
        using var response = await SendAuthorizedAsync(method, path, () => body, ct).ConfigureAwait(false);
        return await ReadAsync<TResponse>(response, ct).ConfigureAwait(false);
    }

    /// <summary>Sends an authorized request whose response has no body worth reading.</summary>
    public async Task SendAsync(HttpMethod method, string path, Func<object?> body, CancellationToken ct = default)
    {
        using var response = await SendAuthorizedAsync(method, path, body, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(HttpMethod method, string path, Func<object?> body, CancellationToken ct)
    {
        var tokens = CurrentTokens() ?? throw new LoginRequiredException("ログインしていません。");
        if (IsNearExpiry(tokens))
        {
            tokens = await RefreshAsync(tokens, force: false, ct).ConfigureAwait(false);
        }

        var response = await SendWithTokenAsync(method, path, body, tokens, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // The access token was rejected (revoked, clock skew, server restart ...): refresh once and retry once.
        response.Dispose();
        tokens = await RefreshAsync(tokens, force: false, ct).ConfigureAwait(false);
        return await SendWithTokenAsync(method, path, body, tokens, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendWithTokenAsync(
        HttpMethod method, string path, Func<object?> body, StoredTokens tokens, CancellationToken ct)
    {
        using var request = NewRequest(method, path, body());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        return await _http.SendAsync(request, ct).ConfigureAwait(false);
    }

    // ---- refresh -----------------------------------------------------------------------------

    /// <param name="seen">The session the caller was using when it decided to refresh.</param>
    /// <param name="force">Refresh even when another caller already did.</param>
    private async Task<StoredTokens> RefreshAsync(StoredTokens? seen, bool force, CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = CurrentTokens()
                ?? throw new LoginRequiredException("ログインしていません。");

            // Someone else refreshed while we waited: use theirs rather than burning another rotation.
            if (!force && !ReferenceEquals(current, seen))
            {
                return current;
            }

            using var request = NewRequest(HttpMethod.Post, "auth/refresh", new RefreshRequest(current.SessionId, current.RefreshToken));
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Expired, logged out, device stopped, or reuse detected (the whole session is revoked).
                var problem = await TryReadProblemAsync(response, ct).ConfigureAwait(false);
                ClearTokens();
                throw new LoginRequiredException(
                    "ログインのセッションの期限が切れたか、取り消されました。",
                    new ApiProblemException(response.StatusCode, problem.Problem, null, problem.Raw));
            }

            var tokens = await ReadAsync<TokenResponse>(response, ct).ConfigureAwait(false);
            var stored = StoredTokens.From(tokens, _time.GetUtcNow());

            // The old refresh token is now dead: save the new one before anything else.
            SetTokens(stored);
            return stored;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private bool IsNearExpiry(StoredTokens tokens) =>
        tokens.AccessTokenExpiresAt - RefreshBeforeExpiry <= _time.GetUtcNow();

    // ---- state -------------------------------------------------------------------------------

    private StoredTokens? CurrentTokens()
    {
        lock (_stateGate)
        {
            if (!_loaded)
            {
                _tokens = _store.Load();
                _loaded = true;
            }

            return _tokens;
        }
    }

    private void SetTokens(StoredTokens tokens)
    {
        lock (_stateGate)
        {
            _store.Save(tokens);
            _tokens = tokens;
            _loaded = true;
        }
    }

    private void ClearTokens()
    {
        lock (_stateGate)
        {
            _store.Clear();
            _tokens = null;
            _loaded = true;
        }
    }

    // ---- HTTP helpers ------------------------------------------------------------------------

    private HttpRequestMessage NewRequest(HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUrl, path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/problem+json"));
        if (DeviceId is { Length: > 0 } deviceId)
        {
            request.Headers.Add(DeviceIdHeader, deviceId);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: ApiJson.Options);
        }

        return request;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ApiJson.Options, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException($"サーバーの応答（{typeof(T).Name}）が空でした。");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"サーバーの応答（{typeof(T).Name}）を読めませんでした: {ex.Message}", ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var (problem, raw) = await TryReadProblemAsync(response, ct).ConfigureAwait(false);
        throw new ApiProblemException(response.StatusCode, problem, RetryAfter(response), raw);
    }

    /// <summary>Reads an RFC 7807 body; when the body is something else, returns a short excerpt of it instead.</summary>
    internal static async Task<(Problem? Problem, string? Raw)> TryReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return (null, null);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null);
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is "application/problem+json" or "application/json" || text.TrimStart().StartsWith('{'))
        {
            try
            {
                var problem = JsonSerializer.Deserialize<Problem>(text, ApiJson.Options);
                if (problem is not null && (problem.Title ?? problem.Detail ?? problem.Type) is not null)
                {
                    return (problem, null);
                }
            }
            catch (JsonException)
            {
            }
        }

        const int max = 300;
        var excerpt = text.Length > max ? text[..max] + "..." : text;
        return (null, excerpt.ReplaceLineEndings(" "));
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    private static Uri NormalizeBaseUrl(Uri url)
    {
        var text = url.GetLeftPart(UriPartial.Path);
        return new Uri(text.EndsWith('/') ? text : text + "/");
    }
}
