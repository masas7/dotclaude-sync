namespace DotClaudeSync.Core.Config;

/// <summary>Where the agent keeps its settings and secrets.</summary>
public static class ConfigPaths
{
    /// <summary>Environment variable that overrides the config folder (tests, CI, portable use).</summary>
    public const string OverrideVariable = "DOTCLAUDE_SYNC_CONFIG_DIR";

    private const string AppFolder = "dotclaude-sync";

    /// <summary>The config folder for the current user and OS.</summary>
    public static string Resolve() => Resolve(
        Environment.GetEnvironmentVariable,
        OperatingSystem.IsWindows(),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Resolves the config folder.
    /// <list type="bullet">
    /// <item><see cref="OverrideVariable"/> when set.</item>
    /// <item>Windows: <c>%APPDATA%\dotclaude-sync</c>.</item>
    /// <item>Elsewhere: <c>$XDG_CONFIG_HOME/dotclaude-sync</c>, or <c>~/.config/dotclaude-sync</c> when
    /// <c>XDG_CONFIG_HOME</c> is unset or not absolute (as the XDG spec says).</item>
    /// </list>
    /// </summary>
    public static string Resolve(Func<string, string?> getEnv, bool isWindows, string appData, string home)
    {
        var overridden = getEnv(OverrideVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return Path.GetFullPath(overridden);
        }

        if (isWindows)
        {
            if (string.IsNullOrEmpty(appData))
            {
                throw new InvalidOperationException("The roaming application data folder (APPDATA) is not available.");
            }

            return Path.Combine(appData, AppFolder);
        }

        var xdg = getEnv("XDG_CONFIG_HOME");
        if (!string.IsNullOrEmpty(xdg) && Path.IsPathRooted(xdg))
        {
            return Path.Combine(xdg, AppFolder);
        }

        if (string.IsNullOrEmpty(home))
        {
            throw new InvalidOperationException("The home folder is not known (HOME is unset).");
        }

        return Path.Combine(home, ".config", AppFolder);
    }

    /// <summary>
    /// Creates the folder if needed. Outside Windows it is created with mode 0700, and an existing
    /// folder that is open to group or others is tightened to 0700.
    /// </summary>
    public static void EnsureDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir, ownerOnly);
        }

        if ((File.GetUnixFileMode(dir) & ~ownerOnly) != 0)
        {
            File.SetUnixFileMode(dir, ownerOnly);
        }
    }
}
