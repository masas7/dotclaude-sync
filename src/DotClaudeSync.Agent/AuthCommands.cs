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
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");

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
                        Console.Error.WriteLine("The password is not accepted on the command line (it would end up in the shell history and process list). Use the prompt or --password-stdin.");
                        return 1;
                    default:
                        Console.Error.WriteLine($"Unknown option: {args[i]}");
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
            Console.Error.WriteLine("No server yet. Use --server <url> (the API base URL, e.g. https://sync.example.com/api/v1).");
            return 1;
        }

        if (!DotClaudeSyncApiClient.TryParseBaseUrl(server, out var baseUrl))
        {
            Console.Error.WriteLine($"Not a valid http(s) URL: {server}");
            return 1;
        }

        if (baseUrl.Scheme == Uri.UriSchemeHttp && !baseUrl.IsLoopback)
        {
            Console.Error.WriteLine("Warning: the server URL is plain http; the password and tokens are sent unencrypted.");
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
            Console.Error.WriteLine("The user and the password must not be empty.");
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
            Console.Error.WriteLine("Login failed: wrong user or password.");
            return 1;
        }
        catch (ApiProblemException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = ex.RetryAfter is { } r ? $" Try again in {Math.Ceiling(r.TotalSeconds)} s." : " Wait a while and try again.";
            Console.Error.WriteLine("Login failed: too many attempts." + wait);
            return 1;
        }
        catch (Exception ex) when (IsReportable(ex))
        {
            Console.Error.WriteLine($"Login failed: {ex.Message}");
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
                Console.Error.WriteLine("The saved device is not known to the server any more; registering this machine as a new device.");
                client.DeviceId = null;
                device = await client.RegisterDeviceAsync(info, cts.Token);
            }
        }
        catch (Exception ex) when (IsReportable(ex))
        {
            Console.Error.WriteLine($"Logged in, but registering this machine failed: {ex.Message}");

            // A session without a device is of no use to the agent: give it back.
            await TryLogoutAsync(client);
            return 1;
        }

        settingsStore.Save(settings with { ServerUrl = baseUrl.ToString(), DeviceId = device.DeviceId });

        Console.WriteLine($"Logged in to {baseUrl} as {user}.");
        Console.WriteLine($"This machine: {device.DeviceName} ({device.DeviceId})");
        return 0;
    }

    // ---- logout ------------------------------------------------------------------------------

    public static async Task<int> LogoutAsync(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"Unknown option: {args[0]}");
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
            Console.WriteLine("Not logged in.");
            return 0;
        }

        if (DotClaudeSyncApiClient.TryParseBaseUrl(settings.ServerUrl, out var baseUrl))
        {
            using var http = NewHttpClient();
            var client = new DotClaudeSyncApiClient(http, baseUrl, tokenStore) { DeviceId = settings.DeviceId };
            if (!await TryLogoutAsync(client))
            {
                Console.Error.WriteLine("Could not revoke the session on the server; the local tokens are deleted anyway.");
            }
        }

        // LogoutAsync clears the tokens itself; this covers the "no server URL" case too.
        tokenStore.Clear();
        Console.WriteLine("Logged out.");
        return 0;
    }

    // ---- status ------------------------------------------------------------------------------

    public static int Status(string[] args)
    {
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"Unknown option: {args[0]}");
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
        Console.WriteLine($"Config folder  {configDir}");
        Console.WriteLine($"Server         {settings.ServerUrl ?? "(not set)"}");
        Console.WriteLine($"Device ID      {settings.DeviceId ?? "(not registered)"}");

        if (tokens is null)
        {
            Console.WriteLine($"Logged in      no{(tokenProblem is null ? string.Empty : $" ({tokenProblem})")}");
            return 0;
        }

        var sessionUsable = tokens.RefreshTokenExpiresAt > now;
        Console.WriteLine($"Logged in      {(sessionUsable ? "yes" : "no (session expired; run `dotclaude-sync login`)")}");
        Console.WriteLine($"Access token   expires {Describe(tokens.AccessTokenExpiresAt, now)}");
        Console.WriteLine($"Session        expires {Describe(tokens.RefreshTokenExpiresAt, now)}");
        Console.WriteLine($"Token file     {secretFile.Path} ({secretFile.Protection})");
        return 0;
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static string Describe(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz");
        return at <= now ? $"{local} (expired)" : $"{local} (in {FormatSpan(at - now)})";
    }

    private static string FormatSpan(TimeSpan span) => span.TotalDays >= 1
        ? $"{(int)span.TotalDays} d {span.Hours} h"
        : span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{(int)Math.Ceiling(span.TotalMinutes)} min";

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

    private static bool IsReportable(Exception ex) => ex is ApiProblemException or LoginRequiredException
        or HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException;

    private static HttpClient NewHttpClient()
    {
        var http = new HttpClient { Timeout = HttpTimeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"dotclaude-sync/{AgentVersion()}");
        return http;
    }

    private static CancellationTokenSource CancelOnCtrlC()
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
        : throw new PlatformNotSupportedException("Only Windows and Linux are supported.");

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
            throw new InvalidOperationException("Input is redirected: pass the user with --user.");
        }

        Console.Error.Write("User: ");
        return Console.ReadLine()?.Trim() ?? string.Empty;
    }

    /// <summary>Reads the first line of stdin as the password (for scripts and CI).</summary>
    private static string ReadPasswordFromStdin()
    {
        if (!Console.IsInputRedirected)
        {
            throw new InvalidOperationException("--password-stdin needs the password piped into stdin.");
        }

        return Console.In.ReadLine() ?? string.Empty;
    }

    /// <summary>Reads the password from the console without echoing it.</summary>
    private static string PromptPassword()
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException("Input is redirected: use --password-stdin to pass the password.");
        }

        Console.Error.Write("Password: ");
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
