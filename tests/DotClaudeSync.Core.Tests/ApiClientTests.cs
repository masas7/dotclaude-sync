using System.Net;
using System.Text;
using DotClaudeSync.Core.Api;
using DotClaudeSync.Core.Config;

namespace DotClaudeSync.Core.Tests;

public class ApiClientTests
{
    private static readonly DeviceInfo Info = new("example-host", OsType.Linux, "0.1.0");

    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly FakeAuthServer _server;
    private readonly InMemoryTokenStore _store = new();

    public ApiClientTests()
    {
        _server = new FakeAuthServer(_time);
    }

    private DotClaudeSyncApiClient NewClient(ITokenStore? store = null) =>
        new(new HttpClient(_server), new Uri(FakeAuthServer.BaseUrl), store ?? _store, _time);

    private async Task<DotClaudeSyncApiClient> LoggedInClientAsync()
    {
        var client = NewClient();
        await client.LoginAsync(_server.User, _server.Password);
        await client.RegisterDeviceAsync(Info);
        _server.Requests.Clear();
        return client;
    }

    private static async Task PingOk(DotClaudeSyncApiClient client)
    {
        var result = await client.SendAsync<Dictionary<string, bool>>(HttpMethod.Get, "ping", null);
        Assert.True(result["ok"]);
    }

    // ---- login and registration --------------------------------------------------------------

    [Fact]
    public async Task Login_then_register_sends_the_expected_requests()
    {
        var client = NewClient();

        var tokens = await client.LoginAsync("example-user", "example-password");
        var device = await client.RegisterDeviceAsync(Info);

        Assert.Equal(2, _server.Requests.Count);

        var login = _server.Requests[0];
        Assert.Equal("auth/login", login.Path);
        Assert.Null(login.Authorization);
        Assert.Null(login.DeviceId);
        Assert.Equal("example-user", (string?)login.Json!["user"]);
        Assert.Equal("example-password", (string?)login.Json!["password"]);

        var register = _server.Requests[1];
        Assert.Equal("devices", register.Path);
        Assert.Equal($"Bearer {tokens.AccessToken}", register.Authorization);
        Assert.Null(register.DeviceId);
        var body = register.Json!.AsObject();
        Assert.True(body.ContainsKey("deviceId"));
        Assert.Null(body["deviceId"]);
        Assert.Equal(tokens.SessionId, (string?)body["sessionId"]);
        Assert.Equal("example-host", (string?)body["deviceName"]);
        Assert.Equal("Linux", (string?)body["osType"]);
        Assert.Equal("0.1.0", (string?)body["agentVersion"]);

        Assert.Equal(device.DeviceId, client.DeviceId);
        Assert.True(device.IsCurrent);

        var saved = _store.Load()!;
        Assert.Equal(tokens.AccessToken, saved.AccessToken);
        Assert.Equal(tokens.RefreshToken, saved.RefreshToken);
        Assert.Equal(tokens.SessionId, saved.SessionId);
        Assert.Equal(_time.GetUtcNow() + _server.AccessLifetime, saved.AccessTokenExpiresAt);
        Assert.Equal(_time.GetUtcNow() + _server.RefreshLifetime, saved.RefreshTokenExpiresAt);
    }

    [Fact]
    public async Task Register_reuses_the_saved_device_id()
    {
        var known = Guid.NewGuid().ToString();
        _server.AddDevice(known);
        var client = NewClient();
        client.DeviceId = known;

        await client.LoginAsync(_server.User, _server.Password);
        var device = await client.RegisterDeviceAsync(Info);

        Assert.Equal(known, device.DeviceId);
        Assert.Equal(known, (string?)_server.Requests[1].Json!["deviceId"]);
        Assert.Equal(known, _server.Requests[1].DeviceId);
    }

    [Fact]
    public async Task Register_with_an_unknown_device_id_is_a_404_problem()
    {
        var client = NewClient();
        client.DeviceId = Guid.NewGuid().ToString();
        await client.LoginAsync(_server.User, _server.Password);

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => client.RegisterDeviceAsync(Info));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Wrong_password_is_a_401_problem_and_saves_nothing()
    {
        var client = NewClient();

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => client.LoginAsync(_server.User, "not-the-password"));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal("Wrong user or password.", ex.Problem!.Detail);
        Assert.DoesNotContain("not-the-password", ex.Message);
        Assert.Null(_store.Load());
        Assert.False(client.HasSession);
    }

    [Fact]
    public async Task Too_many_logins_is_a_429_problem_with_retry_after()
    {
        _server.Override = r =>
        {
            var response = FakeAuthServer.Problem(HttpStatusCode.TooManyRequests, "Too Many Requests", "Slow down.");
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        };

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => NewClient().LoginAsync("u", "p"));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), ex.RetryAfter);
        Assert.Equal("Too Many Requests", ex.Problem!.Title);
    }

    [Fact]
    public async Task Authorized_call_without_a_session_needs_login()
    {
        var ex = await Assert.ThrowsAsync<LoginRequiredException>(() => PingOk(NewClient()));
        Assert.Contains("dotclaude-sync login", ex.Message);
        Assert.Empty(_server.Requests);
    }

    // ---- headers -----------------------------------------------------------------------------

    [Fact]
    public async Task Calls_carry_bearer_and_device_id()
    {
        var client = await LoggedInClientAsync();

        await PingOk(client);

        var ping = Assert.Single(_server.Requests);
        Assert.Equal($"Bearer {_store.Load()!.AccessToken}", ping.Authorization);
        Assert.Equal(client.DeviceId, ping.DeviceId);
    }

    [Fact]
    public async Task A_new_client_picks_up_the_saved_session()
    {
        var first = await LoggedInClientAsync();

        var second = NewClient();
        second.DeviceId = first.DeviceId;
        await PingOk(second);

        Assert.Equal(0, _server.Count("auth/refresh"));
    }

    // ---- refresh -----------------------------------------------------------------------------

    [Fact]
    public async Task Refreshes_shortly_before_expiry_and_saves_the_rotated_token()
    {
        var client = await LoggedInClientAsync();
        var before = _store.Load()!;

        _time.Advance(_server.AccessLifetime - TimeSpan.FromSeconds(30));
        await PingOk(client);

        Assert.Equal(["auth/refresh", "ping"], _server.Requests.Select(r => r.Path));
        var refresh = _server.Requests[0];
        Assert.Null(refresh.Authorization);
        Assert.Equal(before.SessionId, (string?)refresh.Json!["sessionId"]);
        Assert.Equal(before.RefreshToken, (string?)refresh.Json!["refreshToken"]);

        var after = _store.Load()!;
        Assert.NotEqual(before.RefreshToken, after.RefreshToken);
        Assert.NotEqual(before.AccessToken, after.AccessToken);
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.Equal($"Bearer {after.AccessToken}", _server.Requests[1].Authorization);
    }

    [Fact]
    public async Task Does_not_refresh_while_the_token_is_fresh()
    {
        var client = await LoggedInClientAsync();

        _time.Advance(_server.AccessLifetime - TimeSpan.FromMinutes(5));
        await PingOk(client);
        await PingOk(client);

        Assert.Equal(0, _server.Count("auth/refresh"));
    }

    [Fact]
    public async Task Each_refresh_uses_the_latest_refresh_token()
    {
        var client = await LoggedInClientAsync();

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(_server.AccessLifetime);
            await PingOk(client);
        }

        Assert.Equal(3, _server.Count("auth/refresh"));
        var presented = _server.Requests.Where(r => r.Path == "auth/refresh").Select(r => (string?)r.Json!["refreshToken"]).ToList();
        Assert.Equal(presented.Count, presented.Distinct().Count());
    }

    [Fact]
    public async Task Reusing_an_old_refresh_token_revokes_the_session_and_needs_login()
    {
        var client = await LoggedInClientAsync();
        var stale = _store.Load()!;
        await client.RefreshAsync();

        // A copy of the old session (e.g. a stolen file) tries to refresh with the rotated-out token.
        var thiefStore = new InMemoryTokenStore(stale);
        var thief = NewClient(thiefStore);
        await Assert.ThrowsAsync<LoginRequiredException>(() => thief.RefreshAsync());
        Assert.Null(thiefStore.Load());
        Assert.True(_server.IsRevoked(stale.SessionId));

        // The real client's next refresh is rejected as well: the whole session is gone.
        _time.Advance(_server.AccessLifetime);
        var ex = await Assert.ThrowsAsync<LoginRequiredException>(() => PingOk(client));
        Assert.Contains("dotclaude-sync login", ex.Message);
        Assert.Null(_store.Load());
    }

    [Fact]
    public async Task On_401_refreshes_once_and_retries_once()
    {
        var client = await LoggedInClientAsync();
        _server.RejectAccessToken(_store.Load()!.AccessToken);

        await PingOk(client);

        Assert.Equal(["ping", "auth/refresh", "ping"], _server.Requests.Select(r => r.Path));
        Assert.NotEqual(_server.Requests[0].Authorization, _server.Requests[2].Authorization);
    }

    [Fact]
    public async Task A_second_401_after_refresh_is_returned_not_retried_again()
    {
        var client = await LoggedInClientAsync();
        _server.Override = r => r.Path == "ping"
            ? FakeAuthServer.Problem(HttpStatusCode.Unauthorized, "Unauthorized", "Device stopped.")
            : null;

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => PingOk(client));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal(2, _server.Count("ping"));
        Assert.Equal(1, _server.Count("auth/refresh"));
    }

    [Fact]
    public async Task Refresh_rejected_clears_the_tokens_and_asks_for_login()
    {
        var client = await LoggedInClientAsync();
        _server.RevokeAllSessions();
        _time.Advance(_server.AccessLifetime);

        var ex = await Assert.ThrowsAsync<LoginRequiredException>(() => PingOk(client));

        Assert.Contains("dotclaude-sync login", ex.Message);
        var inner = Assert.IsType<ApiProblemException>(ex.InnerException);
        Assert.Equal(HttpStatusCode.Unauthorized, inner.StatusCode);
        Assert.Null(_store.Load());
        Assert.False(client.HasSession);
        Assert.Equal(0, _server.Count("ping"));

        // And it stays logged out without hitting the server again.
        _server.Requests.Clear();
        await Assert.ThrowsAsync<LoginRequiredException>(() => PingOk(client));
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Refresh_failing_with_500_keeps_the_tokens()
    {
        var client = await LoggedInClientAsync();
        var before = _store.Load();
        _server.Override = r => r.Path == "auth/refresh"
            ? FakeAuthServer.Problem(HttpStatusCode.ServiceUnavailable, "Service Unavailable", "Try later.")
            : null;
        _time.Advance(_server.AccessLifetime);

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => PingOk(client));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Same(before, _store.Load());
    }

    [Fact]
    public async Task Concurrent_calls_with_an_expiring_token_share_one_refresh()
    {
        var client = await LoggedInClientAsync();
        _server.RefreshDelay = TimeSpan.FromMilliseconds(200);
        _time.Advance(_server.AccessLifetime);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => PingOk(client))));

        Assert.Equal(1, _server.Count("auth/refresh"));
        Assert.Equal(20, _server.Count("ping"));
    }

    [Fact]
    public async Task Concurrent_401s_share_one_refresh()
    {
        var client = await LoggedInClientAsync();
        _server.RefreshDelay = TimeSpan.FromMilliseconds(200);
        _server.RejectAccessToken(_store.Load()!.AccessToken);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => PingOk(client))));

        Assert.Equal(1, _server.Count("auth/refresh"));
        Assert.False(_server.IsRevoked(_store.Load()!.SessionId));
    }

    // ---- logout ------------------------------------------------------------------------------

    [Fact]
    public async Task Logout_revokes_the_session_and_clears_the_tokens()
    {
        var client = await LoggedInClientAsync();
        var tokens = _store.Load()!;

        await client.LogoutAsync();

        var logout = Assert.Single(_server.Requests);
        Assert.Equal("auth/logout", logout.Path);
        Assert.Equal($"Bearer {tokens.AccessToken}", logout.Authorization);
        Assert.Equal(tokens.SessionId, (string?)logout.Json!["sessionId"]);
        Assert.Equal(tokens.RefreshToken, (string?)logout.Json!["refreshToken"]);
        Assert.True(_server.IsRevoked(tokens.SessionId));
        Assert.Null(_store.Load());
    }

    [Fact]
    public async Task Logout_with_an_expired_access_token_sends_the_rotated_refresh_token()
    {
        var client = await LoggedInClientAsync();
        _time.Advance(_server.AccessLifetime);

        await client.LogoutAsync();

        Assert.Equal(["auth/refresh", "auth/logout"], _server.Requests.Select(r => r.Path));
        var rotated = (string?)_server.Requests[0].Json!["refreshToken"];
        Assert.NotEqual(rotated, (string?)_server.Requests[1].Json!["refreshToken"]);
        Assert.Null(_store.Load());
    }

    [Fact]
    public async Task Logout_clears_the_tokens_even_when_the_server_fails()
    {
        var client = await LoggedInClientAsync();
        _server.Override = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<ApiProblemException>(() => client.LogoutAsync());

        Assert.Null(_store.Load());
    }

    // ---- problem+json ------------------------------------------------------------------------

    [Fact]
    public async Task Problem_json_is_parsed_into_the_exception()
    {
        var client = await LoggedInClientAsync();
        _server.Override = r => FakeAuthServer.Problem(
            HttpStatusCode.BadRequest,
            "Validation failed",
            "One or more fields are invalid.",
            new Dictionary<string, string[]> { ["deviceName"] = ["Too long."], ["osType"] = ["Unknown.", "Required."] });

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => PingOk(client));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        var p = ex.Problem!;
        Assert.Equal("about:blank", p.Type);
        Assert.Equal("Validation failed", p.Title);
        Assert.Equal(400, p.Status);
        Assert.Equal("One or more fields are invalid.", p.Detail);
        Assert.Equal(["Too long."], p.Errors!["deviceName"]);
        Assert.Equal(["Unknown.", "Required."], p.Errors!["osType"]);
        Assert.Contains("HTTP 400 Validation failed: One or more fields are invalid.", ex.Message);
        Assert.Contains("osType: Unknown. Required.", ex.Message);
    }

    [Fact]
    public async Task Non_json_error_body_becomes_a_short_excerpt()
    {
        var client = await LoggedInClientAsync();
        _server.Override = _ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>bad gateway</html>" + new string('x', 1000), Encoding.UTF8, "text/html"),
        };

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => PingOk(client));

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.Null(ex.Problem);
        Assert.Contains("<html>bad gateway</html>", ex.Message);
        Assert.True(ex.Message.Length < 400);
    }

    [Fact]
    public async Task Empty_error_body_still_gives_the_status()
    {
        var client = await LoggedInClientAsync();
        _server.Override = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);

        var ex = await Assert.ThrowsAsync<ApiProblemException>(() => PingOk(client));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Null(ex.Problem);
        Assert.Equal("HTTP 403 Forbidden", ex.Message);
    }

    // ---- misc --------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://sync.example.com/api/v1", "https://sync.example.com/api/v1/")]
    [InlineData("https://sync.example.com/api/v1/", "https://sync.example.com/api/v1/")]
    [InlineData("http://127.0.0.1:4010", "http://127.0.0.1:4010/")]
    [InlineData("  http://localhost:5000/api/v1  ", "http://localhost:5000/api/v1/")]
    public void Accepts_http_and_https_base_urls(string input, string expected)
    {
        Assert.True(DotClaudeSyncApiClient.TryParseBaseUrl(input, out var url));
        Assert.Equal(expected, url.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sync.example.com")]
    [InlineData("ftp://sync.example.com/")]
    [InlineData("https://sync.example.com/api/v1?x=1")]
    [InlineData("https://user:secret@sync.example.com/api/v1")]
    public void Rejects_other_base_urls(string? input)
    {
        Assert.False(DotClaudeSyncApiClient.TryParseBaseUrl(input, out _));
    }

    [Fact]
    public void Paths_are_resolved_under_the_base_path()
    {
        var client = new DotClaudeSyncApiClient(new HttpClient(), new Uri("https://sync.example.com/api/v1"), _store);
        Assert.Equal("https://sync.example.com/api/v1/", client.BaseUrl.ToString());
        Assert.Equal("https://sync.example.com/api/v1/auth/login", new Uri(client.BaseUrl, "auth/login").ToString());
    }

    [Fact]
    public void Secrets_do_not_show_up_in_ToString()
    {
        Assert.DoesNotContain("example-password", new LoginRequest("example-user", "example-password").ToString());
        Assert.DoesNotContain("refresh-1", new RefreshRequest("s", "refresh-1").ToString());
        Assert.DoesNotContain("refresh-1", new LogoutRequest("s", "refresh-1").ToString());

        var tokens = new TokenResponse("access-1", 900, "refresh-1", 3600, "session-1");
        Assert.DoesNotContain("access-1", tokens.ToString());
        Assert.DoesNotContain("refresh-1", tokens.ToString());

        var stored = StoredTokens.From(tokens, DateTimeOffset.UnixEpoch);
        Assert.DoesNotContain("access-1", stored.ToString());
        Assert.DoesNotContain("refresh-1", stored.ToString());
    }
}
