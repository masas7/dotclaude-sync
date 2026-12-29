using System.Text;
using DotClaudeSync.Agent;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintUsage();
    return args.Length == 0 ? 1 : 0;
}

switch (args[0])
{
    case "scan":
        return ScanCommand.Run(args[1..]);
    case "files":
        return FilesCommand.Run(args[1..]);
    case "login":
        return await AuthCommands.LoginAsync(args[1..]);
    case "logout":
        return await AuthCommands.LogoutAsync(args[1..]);
    case "status":
        return AuthCommands.Status(args[1..]);
    default:
        Console.Error.WriteLine($"Unknown command: {args[0]}");
        PrintUsage();
        return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        dotclaude-sync agent

        Usage:
          dotclaude-sync scan [--root <path>]... [--skip <name>]... [--json <file>]
          dotclaude-sync files [--root <path>]... [--skip <name>]... [--json <file>]   同期の対象とハッシュの一覧（読むだけ。詳しくは files --help）
          dotclaude-sync login [--server <url>] [--user <id>] [--password-stdin] [--device-name <name>]
          dotclaude-sync logout
          dotclaude-sync status

        Commands:
          scan    Find git clones and group them by normalized remote URL (read-only).
          login   Log in with ID and password, and register this machine.
          logout  Revoke the session on the server (best effort) and delete the saved tokens.
          status  Show the server, this machine's ID and whether you are logged in (never the tokens).

        Options for scan:
          --root <path>   Folder to search (repeatable). Default: every fixed drive on Windows,
                          the home folder elsewhere.
          --skip <name>   Extra folder name to skip at any depth (repeatable).
          --json <file>   Also write the result as JSON.

        Options for login:
          --server <url>        API base URL (e.g. https://sync.example.com/api/v1). Remembered;
                                needed the first time only.
          --user <id>           Login ID. Asked on the console when omitted.
          --password-stdin      Read the password from the first line of stdin (scripts, CI).
                                Otherwise it is asked on the console without echo.
                                The password is never accepted as an argument, saved or logged.
          --device-name <name>  Name of this machine on the server. Default: the host name.

        Environment:
          DOTCLAUDE_SYNC_CONFIG_DIR  Use this folder for settings and tokens instead of the default
                                     (%APPDATA%\dotclaude-sync on Windows,
                                     $XDG_CONFIG_HOME/dotclaude-sync or ~/.config/dotclaude-sync elsewhere).
        """);
}
