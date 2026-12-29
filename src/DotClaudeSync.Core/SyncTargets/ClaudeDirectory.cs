namespace DotClaudeSync.Core.SyncTargets;

/// <summary>Where Claude Code keeps the user's files, and what must never be read.</summary>
public static class ClaudeDirectory
{
    /// <summary>Claude Code's variable that moves <c>~/.claude</c>.</summary>
    public const string ConfigDirVariable = "CLAUDE_CONFIG_DIR";

    /// <summary>
    /// File names that are never opened, wherever they are: credentials and the account / machine ids in
    /// <c>~/.claude.json</c> (spec 1.3, fixed). Compared case-insensitively.
    /// </summary>
    public static readonly IReadOnlyList<string> NeverReadFileNames = [".credentials.json", ".claude.json"];

    public static string Resolve() => Resolve(
        Environment.GetEnvironmentVariable,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary><c>CLAUDE_CONFIG_DIR</c> when set, otherwise <c>&lt;home&gt;/.claude</c>.</summary>
    public static string Resolve(Func<string, string?> getEnv, string home)
    {
        var overridden = getEnv(ConfigDirVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return Path.GetFullPath(overridden);
        }

        if (string.IsNullOrEmpty(home))
        {
            throw new InvalidOperationException("The home folder is not known.");
        }

        return Path.Combine(home, ".claude");
    }

    public static bool IsNeverRead(string path)
    {
        var name = Path.GetFileName(path);
        return NeverReadFileNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }
}
