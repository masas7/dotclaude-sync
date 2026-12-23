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

        Commands:
          scan    Find git clones and group them by normalized remote URL (read-only).

        Options for scan:
          --root <path>   Folder to search (repeatable). Default: every fixed drive on Windows,
                          the home folder elsewhere.
          --skip <name>   Extra folder name to skip at any depth (repeatable).
          --json <file>   Also write the result as JSON.
        """);
}
