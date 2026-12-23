using DotClaudeSync.Core.Remotes;

namespace DotClaudeSync.Core.Git;

/// <summary>How a working folder is attached to its git data.</summary>
public enum CloneKind
{
    /// <summary><c>.git</c> is a directory: an ordinary clone.</summary>
    Clone,

    /// <summary><c>.git</c> is a file pointing into <c>…/worktrees/…</c>: a linked worktree.</summary>
    Worktree,

    /// <summary><c>.git</c> is a file pointing into <c>…/modules/…</c>: a submodule.</summary>
    Submodule,

    /// <summary><c>.git</c> is a file pointing elsewhere (e.g. <c>--separate-git-dir</c>).</summary>
    SeparateGitDir,
}

/// <summary>A remote of a clone, with its normalized identity.</summary>
/// <param name="Name">Remote name (e.g. "origin").</param>
/// <param name="Url">URL after <c>insteadOf</c> rewriting, credentials masked.</param>
/// <param name="Normalized">Normalized identity.</param>
public sealed record CloneRemote(string Name, string Url, NormalizedRemote Normalized);

/// <summary>A git working folder found on disk.</summary>
public sealed record CloneInfo
{
    /// <summary>Working folder (the folder that contains <c>.git</c>).</summary>
    public required string Path { get; init; }

    public required CloneKind Kind { get; init; }

    /// <summary>The git directory (for a worktree: its private gitdir).</summary>
    public string? GitDir { get; init; }

    /// <summary>The config file the remotes were read from.</summary>
    public string? ConfigPath { get; init; }

    public IReadOnlyList<CloneRemote> Remotes { get; init; } = [];

    /// <summary><c>origin</c> if present, otherwise the first remote; null if there are none.</summary>
    public CloneRemote? Selected { get; init; }

    public bool HasMultipleRemotes => Remotes.Count > 1;

    public bool IsLocalOnly => Remotes.Count == 0 && Error is null;

    /// <summary>Problem reading this clone (broken gitdir link, unreadable config …), or null.</summary>
    public string? Error { get; init; }
}

/// <summary>Reads what a <c>.git</c> entry points to and which remotes the repository has.</summary>
public static class GitCloneInspector
{
    /// <summary>Result of reading a <c>.git</c> file.</summary>
    public sealed record GitFileInfo(CloneKind Kind, string? GitDir, string? CommonDir, string? Error);

    /// <summary>
    /// Inspects a working folder that contains a <c>.git</c> entry.
    /// </summary>
    /// <param name="workDir">The folder containing <c>.git</c>.</param>
    /// <param name="dotGitIsDirectory">Whether <c>.git</c> is a directory (true) or a file (false).</param>
    /// <param name="extraInsteadOf">Rules from outside the repository (e.g. the user's global config).</param>
    public static CloneInfo Inspect(string workDir, bool dotGitIsDirectory, IReadOnlyList<InsteadOfRule>? extraInsteadOf = null)
    {
        var dotGit = System.IO.Path.Combine(workDir, ".git");
        CloneKind kind;
        string? gitDir;
        string? configDir;

        if (dotGitIsDirectory)
        {
            kind = CloneKind.Clone;
            gitDir = dotGit;
            configDir = dotGit;
        }
        else
        {
            var info = ReadGitFile(dotGit);
            if (info.Error is not null)
            {
                return new CloneInfo { Path = workDir, Kind = info.Kind, GitDir = info.GitDir, Error = info.Error };
            }

            kind = info.Kind;
            gitDir = info.GitDir;
            configDir = info.CommonDir ?? info.GitDir;
        }

        var configPath = System.IO.Path.Combine(configDir!, "config");
        GitConfig? config;
        try
        {
            config = GitConfig.Load(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CloneInfo
            {
                Path = workDir, Kind = kind, GitDir = gitDir, ConfigPath = configPath,
                Error = $"cannot read config: {ex.GetType().Name}",
            };
        }

        if (config is null)
        {
            return new CloneInfo
            {
                Path = workDir, Kind = kind, GitDir = gitDir, ConfigPath = configPath,
                Error = "config file not found",
            };
        }

        var rules = config.GetInsteadOfRules().Concat(extraInsteadOf ?? []).ToList();
        var remotes = config.GetRemotes()
            .Select(r =>
            {
                var url = GitConfig.ApplyInsteadOf(r.Url, rules);
                var n = RemoteUrlNormalizer.Normalize(url);
                return new CloneRemote(r.Name, n.RedactedUrl, n);
            })
            .ToList();

        var selected = remotes.FirstOrDefault(r => r.Name == "origin") ?? remotes.FirstOrDefault();
        return new CloneInfo
        {
            Path = workDir,
            Kind = kind,
            GitDir = gitDir,
            ConfigPath = configPath,
            Remotes = remotes,
            Selected = selected,
        };
    }

    /// <summary>
    /// Reads a <c>.git</c> file (<c>gitdir: &lt;path&gt;</c>) and classifies it.
    /// A gitdir under <c>/worktrees/</c> is a worktree, under <c>/modules/</c> a submodule.
    /// For a worktree, <c>commondir</c> is followed to find the shared config.
    /// </summary>
    public static GitFileInfo ReadGitFile(string dotGitFile)
    {
        string text;
        try
        {
            text = File.ReadAllText(dotGitFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GitFileInfo(CloneKind.SeparateGitDir, null, null, $"cannot read .git file: {ex.GetType().Name}");
        }

        string? value = null;
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim().TrimStart('\uFEFF');
            if (t.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                value = t["gitdir:".Length..].Trim();
                break;
            }
        }

        if (string.IsNullOrEmpty(value))
        {
            return new GitFileInfo(CloneKind.SeparateGitDir, null, null, ".git file has no gitdir line");
        }

        var baseDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dotGitFile))!;
        string gitDir;
        try
        {
            gitDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new GitFileInfo(CloneKind.SeparateGitDir, null, null, "invalid gitdir path");
        }

        var normalized = gitDir.Replace('\\', '/');
        var kind = Classify(normalized);

        string? commonDir = null;
        if (Directory.Exists(gitDir))
        {
            var commonFile = System.IO.Path.Combine(gitDir, "commondir");
            if (File.Exists(commonFile))
            {
                try
                {
                    var rel = File.ReadAllText(commonFile).Trim();
                    if (rel.Length > 0)
                    {
                        commonDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(gitDir, rel));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // fall back below
                }

                kind = CloneKind.Worktree;
            }
            else if (kind == CloneKind.Worktree)
            {
                // ".../.git/worktrees/<name>" -> ".../.git"
                commonDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(gitDir, "..", ".."));
            }

            return new GitFileInfo(kind, gitDir, commonDir, null);
        }

        return new GitFileInfo(kind, gitDir, null, "gitdir target does not exist");
    }

    private static CloneKind Classify(string gitDirWithSlashes)
    {
        // A worktree of a submodule lives at ".../modules/<sub>/worktrees/<name>": the last marker wins.
        var w = gitDirWithSlashes.LastIndexOf("/worktrees/", StringComparison.OrdinalIgnoreCase);
        var m = gitDirWithSlashes.LastIndexOf("/modules/", StringComparison.OrdinalIgnoreCase);
        if (w < 0 && m < 0)
        {
            return CloneKind.SeparateGitDir;
        }

        return w > m ? CloneKind.Worktree : CloneKind.Submodule;
    }
}
