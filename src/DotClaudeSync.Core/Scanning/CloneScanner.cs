using System.Diagnostics;
using System.IO.Enumeration;
using DotClaudeSync.Core.Git;

namespace DotClaudeSync.Core.Scanning;

/// <summary>Options for <see cref="CloneScanner"/>.</summary>
public sealed class ScanOptions
{
    /// <summary>Folders to search. When empty, <see cref="CloneScanner.DefaultRoots"/> is used.</summary>
    public List<string> Roots { get; } = [];

    /// <summary>Folder names that are never entered, at any depth (case-insensitive).</summary>
    public HashSet<string> SkipNames { get; } = new(CloneScanner.DefaultSkipNames, StringComparer.OrdinalIgnoreCase);

    /// <summary>Folder names that are not entered when they sit directly under a volume root (case-insensitive).</summary>
    public HashSet<string> SkipNamesAtVolumeRoot { get; } = new(CloneScanner.DefaultSkipNamesAtVolumeRoot, StringComparer.OrdinalIgnoreCase);

    /// <summary>Absolute folders that are never entered (e.g. /proc on Linux).</summary>
    public List<string> SkipPaths { get; } = [.. CloneScanner.DefaultSkipPaths];

    /// <summary>Extra <c>insteadOf</c> rules applied to every repository (e.g. from the user's global git config).</summary>
    public List<InsteadOfRule> GlobalInsteadOf { get; } = [];
}

/// <summary>Counters collected while walking the file system.</summary>
public sealed class ScanStats
{
    public long DirectoriesVisited { get; set; }

    /// <summary>Folders that could not be listed because access was denied.</summary>
    public long AccessDenied { get; set; }

    /// <summary>Folders that could not be listed for another reason (vanished, I/O error …).</summary>
    public long OtherErrors { get; set; }

    /// <summary>Symbolic links / junctions to folders that were not followed.</summary>
    public long ReparsePointsSkipped { get; set; }

    /// <summary>Folders not entered because of the skip lists.</summary>
    public long SkippedByName { get; set; }
}

/// <summary>Everything one scan found.</summary>
public sealed class ScanResult
{
    public required IReadOnlyList<string> Roots { get; init; }

    /// <summary>Roots that did not exist (or were not folders).</summary>
    public required IReadOnlyList<string> MissingRoots { get; init; }

    /// <summary>All working folders found, sorted by path.</summary>
    public required IReadOnlyList<CloneInfo> Clones { get; init; }

    public required ScanStats Stats { get; init; }

    public required TimeSpan Elapsed { get; init; }

    public bool Cancelled { get; init; }
}

/// <summary>
/// Walks folders looking for git working folders (a <c>.git</c> directory or file).
/// Read-only; does not start <c>git</c>. Symbolic links and junctions are not followed.
/// Nested clones and submodules are found because the walk continues below a clone (only <c>.git</c> itself is skipped).
/// </summary>
public static class CloneScanner
{
    public static readonly IReadOnlyList<string> DefaultSkipNames =
    [
        ".git", "node_modules", "bin", "obj", ".vs",
        "AppData", "$Recycle.Bin", "System Volume Information",
        ".nuget", ".npm", ".cache", ".cargo", ".rustup", ".gradle", ".m2",
        "__pycache__", ".venv", ".tox",
    ];

    /// <summary>Windows system folders; only skipped directly under a drive root so that a project
    /// folder that happens to be called e.g. "Windows" deeper down is still searched.</summary>
    public static readonly IReadOnlyList<string> DefaultSkipNamesAtVolumeRoot =
    [
        "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "Recovery", "PerfLogs", "$WinREAgent", "$WINDOWS.~BT", "$Windows.~WS", "Config.Msi", "MSOCache",
    ];

    public static IReadOnlyList<string> DefaultSkipPaths =>
        OperatingSystem.IsWindows() ? [] : ["/proc", "/sys", "/dev", "/run"];

    /// <summary>Windows: the root of every ready fixed drive. Elsewhere: the user's home folder.</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            return DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .ToList();
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? ["/"] : [home];
    }

    public static ScanResult Scan(ScanOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sw = Stopwatch.StartNew();
        var roots = options.Roots.Count > 0 ? options.Roots.ToList() : DefaultRoots().ToList();
        var stats = new ScanStats();
        var missing = new List<string>();
        var clones = new List<CloneInfo>();
        var seenWorkDirs = new HashSet<string>(PathComparer);
        var skipPaths = options.SkipPaths.Select(TrimEndSeparator).ToHashSet(PathComparer);
        var cancelled = false;

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            MatchType = MatchType.Simple,
        };

        foreach (var rootArg in roots)
        {
            string root;
            try
            {
                root = Path.GetFullPath(rootArg);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                missing.Add(rootArg);
                continue;
            }

            if (!Directory.Exists(root))
            {
                missing.Add(rootArg);
                continue;
            }

            var stack = new Stack<string>();
            stack.Push(root);
            var entries = new List<Entry>();

            while (stack.Count > 0)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var dir = stack.Pop();
                stats.DirectoriesVisited++;
                entries.Clear();

                try
                {
                    var e = new FileSystemEnumerable<Entry>(
                        dir,
                        (ref FileSystemEntry fe) => new Entry(
                            fe.FileName.ToString(),
                            fe.IsDirectory,
                            (fe.Attributes & FileAttributes.ReparsePoint) != 0),
                        enumOptions);
                    entries.AddRange(e);
                }
                catch (UnauthorizedAccessException)
                {
                    stats.AccessDenied++;
                    continue;
                }
                catch (Exception ex) when (ex is IOException or System.Security.SecurityException)
                {
                    stats.OtherErrors++;
                    continue;
                }

                var isVolumeRoot = IsVolumeRoot(dir);
                bool? dotGitIsDir = null;
                foreach (var entry in entries)
                {
                    if (entry.Name == ".git")
                    {
                        // A ".git" symlink is unusual; treat its kind by what it looks like.
                        dotGitIsDir = entry.IsDirectory;
                        continue;
                    }

                    if (!entry.IsDirectory)
                    {
                        continue;
                    }

                    if (entry.IsReparsePoint)
                    {
                        stats.ReparsePointsSkipped++;
                        continue;
                    }

                    if (options.SkipNames.Contains(entry.Name) ||
                        (isVolumeRoot && options.SkipNamesAtVolumeRoot.Contains(entry.Name)))
                    {
                        stats.SkippedByName++;
                        continue;
                    }

                    var child = Path.Join(dir, entry.Name);
                    if (skipPaths.Count > 0 && skipPaths.Contains(child))
                    {
                        stats.SkippedByName++;
                        continue;
                    }

                    stack.Push(child);
                }

                if (dotGitIsDir is { } isDir && seenWorkDirs.Add(TrimEndSeparator(dir)))
                {
                    clones.Add(GitCloneInspector.Inspect(TrimEndSeparator(dir), isDir, options.GlobalInsteadOf));
                }
            }

            if (cancelled)
            {
                break;
            }
        }

        clones.Sort((a, b) => PathComparer.Compare(a.Path, b.Path));
        sw.Stop();
        return new ScanResult
        {
            Roots = roots,
            MissingRoots = missing,
            Clones = clones,
            Stats = stats,
            Elapsed = sw.Elapsed,
            Cancelled = cancelled,
        };
    }

    /// <summary>Loads <c>insteadOf</c> rules from the user's global git config files (if any).</summary>
    public static IReadOnlyList<InsteadOfRule> LoadGlobalInsteadOf()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(home))
        {
            candidates.Add(Path.Join(home, ".gitconfig"));
            candidates.Add(Path.Join(string.IsNullOrEmpty(xdg) ? Path.Join(home, ".config") : xdg, "git", "config"));
        }

        var rules = new List<InsteadOfRule>();
        foreach (var file in candidates)
        {
            try
            {
                if (GitConfig.Load(file) is { } cfg)
                {
                    rules.AddRange(cfg.GetInsteadOfRules());
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // ignore: global rules are a best-effort extra
            }
        }

        return rules;
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool IsVolumeRoot(string dir)
    {
        var root = Path.GetPathRoot(dir);
        return !string.IsNullOrEmpty(root) && PathComparer.Equals(TrimEndSeparator(root), TrimEndSeparator(dir));
    }

    private static string TrimEndSeparator(string path)
    {
        var root = Path.GetPathRoot(path);
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || (root is not null && trimmed.Length < root.Length) ? root ?? path : trimmed;
    }

    private readonly record struct Entry(string Name, bool IsDirectory, bool IsReparsePoint);
}
