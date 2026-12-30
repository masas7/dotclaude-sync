using System.Net;
using System.Reflection;
using System.Text;
using DotClaudeSync.Core.Api;
using DotClaudeSync.Core.Config;

namespace DotClaudeSync.Agent;

/// <summary><c>login</c>, <c>logout</c> and <c>status</c>.</summary>
internal static class AuthCommands
{
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(30);

    // ---- login -------------------------------------------------------------------------------

    public static async Task<int> LoginAsync(string[] args)
    {
        string? server = null;
        string? user = null;
        string? deviceName = null;
        var passwordFromStdin = false;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} には値が必要です。");

            try
            {
                switch (args[i])
                {
                    case "--server":
                        server = Next();
                        break;
                    case "--user":
                        user = Next();
                        break;
                    case "--device-name":
                        deviceName = Next();
                        break;
                    case "--password-stdin":
                        passwordFromStdin = true;
                        break;
                    case "--password" or "-p":
                        Console.Error.WriteLine("パスワードはコマンドラインでは受け付けません（シェルの履歴やプロセスの一覧に残るため）。入力を求められたときに入れるか、--password-stdin を使ってください。");
                        return 1;
                    default:
                        Console.Error.WriteLine($"知らないオプションです: {args[i]}");
                        return 1;
                }
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        var configDir = ConfigPaths.Resolve();
        var settingsStore = new SettingsStore(configDir);
        var settings = settingsStore.Load();
        var tokenStore = new SecretFileTokenStore(SecretFile.ForCurrentOs(configDir));

        server ??= settings.ServerUrl;
        if (server is null)
        {
            Console.Error.WriteLine("接続先がまだ決まっていません。--server <url> で API のベースの URL を指定してください（例: https://sync.example.com/api/v1）。");
            return 1;
        }

        if (!DotClaudeSyncApiClient.TryParseBaseUrl(server, out var baseUrl))
        {
            Console.Error.WriteLine($"http(s) の URL として正しくありません: {server}");
            return 1;
        }

        if (baseUrl.Scheme == Uri.UriSchemeHttp && !baseUrl.IsLoopback)
        {
            Console.Error.WriteLine("警告: 接続先の URL が http のため、パスワードとトークンが暗号化されずに送られます。");
        }

        // A device ID only means something to the server that issued it.
        var sameServer = settings.ServerUrl is not null
            && DotClaudeSyncApiClient.TryParseBaseUrl(settings.ServerUrl, out var savedUrl)
            && savedUrl == baseUrl;
        var deviceId = sameServer ? settings.DeviceId : null;

        string password;
        try
        {
            user ??= PromptUser();
            password = passwordFromStdin ? ReadPasswordFromStdin() : PromptPassword();
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("ユーザーとパスワードは空にできません。");
            return 1;
        }

        using var http = NewHttpClient();
        var client = new DotClaudeSyncApiClient(http, baseUrl, tokenStore) { DeviceId = deviceId };
        using var cts = CancelOnCtrlC();

        try
        {
            // On success this replaces any saved session; on failure the saved one is left alone.
            await client.LoginAsync(user, password, cts.Token);
        }
        catch (ApiProblemException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            Console.Error.WriteLine("ログインできませんでした: ユーザーかパスワードが違います。");
            return 1;
        }
        catch (ApiProblemException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = ex.RetryAfter is { } r ? $"{Math.Ceiling(r.TotalSeconds)} 秒後にやり直してください。" : "しばらく待ってからやり直してください。";
            Console.Error.WriteLine("ログインできませんでした: 試行の回数が多すぎます。" + wait);
            return 1;
        }
        catch (Exception ex) when (IsReportable(ex))
        {
            Console.Error.WriteLine($"ログインできませんでした: {Explain(ex)}");
            return 1;
        }
        finally
        {
            password = string.Empty;
        }

        var info = new DeviceInfo(deviceName ?? Environment.MachineName, CurrentOsType(), AgentVersion());
        Device device;
        try
        {
            try
            {
                device = await client.RegisterDeviceAsync(info, cts.Token);
            }
            catch (ApiProblemException ex) when (ex.StatusCode == HttpStatusCode.NotFound && client.DeviceId is not null)
            {
                // The saved machine was removed on the server (e.g. stopped from the web UI): register anew.
                Console.Error.WriteLine("保存していたマシンがサーバーにありません。このマシンを新しく登録します。");
                client.DeviceId = null;
                device = await client.RegisterDeviceAsync(info, cts.Token);
            }
        }
        catch (Exception ex) when (IsReportable(ex))
        {
            Console.Error.WriteLine($"ログインはできましたが、このマシンを登録できませんでした: {Explain(ex)}");

            // A session without a device is of no use to the agent: give it back.
            await TryLogoutAsync(client);
            return 1;
        }

        settingsStore.Save(settings with { ServerUrl = baseUrl.ToString(), DeviceId = device.DeviceId });

        Console.WriteLine($"ログインしました: {baseUrl}（{user}）");
        Console.WriteLine($"このマシン: {device.DeviceName}（{device.DeviceId}）");
        return 0;
    }

    // ---- logout ------------------------------------------------------------------------------

    public static async Task<int> LogoutAsync(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"知らないオプションです: {args[0]}");
            return 1;
        }

        var configDir = ConfigPaths.Resolve();
        var settings = new SettingsStore(configDir).Load();
        var tokenStore = new SecretFileTokenStore(SecretFile.ForCurrentOs(configDir));

        StoredTokens? tokens;
        try
        {
            tokens = tokenStore.Load();
        }
        catch (InvalidDataException)
        {
            tokens = null;
        }

        if (tokens is null)
        {
            tokenStore.Clear();
            Console.WriteLine("ログインしていません。");
            return 0;
        }

        if (DotClaudeSyncApiClient.TryParseBaseUrl(settings.ServerUrl, out var baseUrl))
        {
            using var http = NewHttpClient();
            var client = new DotClaudeSyncApiClient(http, baseUrl, tokenStore) { DeviceId = settings.DeviceId };
            if (!await TryLogoutAsync(client))
            {
                Console.Error.WriteLine("サーバーのセッションを取り消せませんでした。手元のトークンは消します。");
            }
        }

        // LogoutAsync clears the tokens itself; this covers the "no server URL" case too.
        tokenStore.Clear();
        Console.WriteLine("ログアウトしました。");
        return 0;
    }

    // ---- status ------------------------------------------------------------------------------

    public static int Status(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"知らないオプションです: {args[0]}");
            return 1;
        }

        var configDir = ConfigPaths.Resolve();
        var settings = new SettingsStore(configDir).Load();
        var secretFile = SecretFile.ForCurrentOs(configDir);

        StoredTokens? tokens = null;
        string? tokenProblem = null;
        try
        {
            tokens = new SecretFileTokenStore(secretFile).Load();
        }
        catch (InvalidDataException ex)
        {
            tokenProblem = ex.Message;
        }

        var now = DateTimeOffset.Now;
        Row("設定フォルダー", configDir);
        Row("接続先", settings.ServerUrl ?? "（未設定）");
        Row("マシン ID", settings.DeviceId ?? "（未登録）");

        if (tokens is null)
        {
            Row("ログイン", $"いいえ{(tokenProblem is null ? string.Empty : $"（{tokenProblem}）")}");
            return 0;
        }

        var sessionUsable = tokens.RefreshTokenExpiresAt > now;
        Row("ログイン", sessionUsable ? "はい" : "いいえ（セッションの期限切れ。`dotclaude-sync login` を実行してください）");
        Row("アクセストークン", $"期限 {Describe(tokens.AccessTokenExpiresAt, now)}");
        Row("セッション", $"期限 {Describe(tokens.RefreshTokenExpiresAt, now)}");
        Row("トークンファイル", $"{secretFile.Path}（{secretFile.Protection}）");
        return 0;

        // The longest label is 8 full-width characters (16 columns); two spaces after it.
        static void Row(string label, string value) => Console.WriteLine($"{DisplayWidth.PadRight(label, 18)}{value}");
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static string Describe(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
        return at <= now ? $"{local}（期限切れ）" : $"{local}（あと {FormatSpan(at - now)}）";
    }

    private static string FormatSpan(TimeSpan span) => span.TotalDays >= 1
        ? $"{(int)span.TotalDays} 日 {span.Hours} 時間"
        : span.TotalHours >= 1 ? $"{(int)span.TotalHours} 時間 {span.Minutes} 分" : $"{(int)Math.Ceiling(span.TotalMinutes)} 分";

    private static async Task<bool> TryLogoutAsync(DotClaudeSyncApiClient client)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await client.LogoutAsync(cts.Token);
            return true;
        }
        catch (Exception ex) when (IsReportable(ex) || ex is LoginRequiredException)
        {
            return false;
        }
    }

    /// <summary>A message for the screen; .NET's own network messages are English, so they get a Japanese lead.</summary>
    internal static string Explain(Exception ex) => ex switch
    {
        TaskCanceledException => "サーバーから応答がありませんでした（時間切れか中止）。",
        HttpRequestException => $"サーバーに接続できませんでした（{ex.Message}）",
        _ => ex.Message,
    };

    internal static bool IsReportable(Exception ex) => ex is ApiProblemException or LoginRequiredException
        or HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException;

    internal static HttpClient NewHttpClient()
    {
        var http = new HttpClient { Timeout = HttpTimeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"dotclaude-sync/{AgentVersion()}");
        return http;
    }

    internal static CancellationTokenSource CancelOnCtrlC()
    {
        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        return cts;
    }

    private static OsType CurrentOsType() =>
        OperatingSystem.IsWindows() ? OsType.Windows
        : OperatingSystem.IsLinux() ? OsType.Linux
        : throw new PlatformNotSupportedException("対応している OS は Windows と Linux だけです。");

    internal static string AgentVersion()
    {
        var v = typeof(AuthCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "0.0.0";
        var plus = v.IndexOf('+');
        return plus >= 0 ? v[..plus] : v;
    }

    private static string PromptUser()
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException("入力がリダイレクトされています。ユーザーは --user で指定してください。");
        }

        Console.Error.Write("ユーザー: ");
        return Console.ReadLine()?.Trim() ?? string.Empty;
    }

    /// <summary>Reads the first line of stdin as the password (for scripts and CI).</summary>
    private static string ReadPasswordFromStdin()
    {
        if (!Console.IsInputRedirected)
        {
            throw new InvalidOperationException("--password-stdin を使うときは、パスワードを標準入力にパイプで渡してください。");
        }

        // A BOM can come first when the caller's shell writes UTF-8 with a preamble.
        return (Console.In.ReadLine() ?? string.Empty).TrimStart('\uFEFF');
    }

    /// <summary>Reads the password from the console without echoing it.</summary>
    private static string PromptPassword()
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException("入力がリダイレクトされています。パスワードは --password-stdin で渡してください。");
        }

        Console.Error.Write("パスワード: ");
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                }

                continue;
            }

            if (key.Key == ConsoleKey.Escape)
            {
                sb.Clear();
                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
            }
        }

        Console.Error.WriteLine();
        var password = sb.ToString();
        sb.Clear();
        return password;
    }
}
