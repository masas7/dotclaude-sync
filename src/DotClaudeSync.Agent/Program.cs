using DotClaudeSync.Agent;

// Japanese messages: write UTF-8 (no BOM) and read stdin (--password-stdin) as UTF-8.
// The console code pages are shared with the parent shell, so they are put back on exit.
using var consoleEncoding = ConsoleEncoding.UseUtf8();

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
    case "push":
        return await PushCommand.RunAsync(args[1..]);
    case "login":
        return await AuthCommands.LoginAsync(args[1..]);
    case "logout":
        return await AuthCommands.LogoutAsync(args[1..]);
    case "status":
        return AuthCommands.Status(args[1..]);
    default:
        Console.Error.WriteLine($"知らないコマンドです: {args[0]}");
        PrintUsage();
        return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        dotclaude-sync エージェント

        使い方:
          dotclaude-sync scan [--root <path>]... [--skip <name>]... [--json <file>]
          dotclaude-sync files [--root <path>]... [--skip <name>]... [--json <file>]   同期の対象とハッシュの一覧（読むだけ。詳しくは files --help）
          dotclaude-sync push [--dry-run] [--root <path>]... [--skip <name>]...       変わったファイルをサーバーへ送る（詳しくは push --help）
          dotclaude-sync login [--server <url>] [--user <id>] [--password-stdin] [--device-name <name>]
          dotclaude-sync logout
          dotclaude-sync status

        コマンド:
          scan    git のクローンを探し、正規化したリモートの URL ごとにまとめます（読むだけです）。
          login   ID とパスワードでログインし、このマシンを登録します。
          logout  サーバーのセッションを取り消し（できる範囲で）、保存したトークンを消します。
          status  接続先・このマシンの ID・ログインしているかを表示します（トークンは表示しません）。

        scan のオプション:
          --root <path>   探すフォルダー（複数指定できます）。既定: Windows はすべての固定ドライブ、
                          それ以外はホームフォルダー。
          --skip <name>   どの深さでも飛ばすフォルダー名を追加します（複数指定できます）。
          --json <file>   結果を JSON でも書き出します。

        login のオプション:
          --server <url>        API のベースの URL（例: https://sync.example.com/api/v1）。覚えておくので、
                                最初の 1 回だけ指定すれば十分です。
          --user <id>           ログイン ID。省くとコンソールで聞きます。
          --password-stdin      パスワードを標準入力の 1 行目から読みます（スクリプト・CI 向け）。
                                省くとコンソールで聞きます（入力は表示しません）。
                                パスワードは引数では受け付けず、保存もログへの記録もしません。
          --device-name <name>  サーバーに登録するこのマシンの名前。既定: ホスト名。

        環境変数:
          DOTCLAUDE_SYNC_CONFIG_DIR  設定とトークンを、既定の場所の代わりにこのフォルダーに置きます
                                     （既定: Windows は %APPDATA%\dotclaude-sync、それ以外は
                                     $XDG_CONFIG_HOME/dotclaude-sync か ~/.config/dotclaude-sync）。
        """);
}
