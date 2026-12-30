using System.IO.Enumeration;
using System.Text.Json;
using DotClaudeSync.Core.Git;
using DotClaudeSync.Core.Remotes;
using DotClaudeSync.Core.Scanning;

namespace DotClaudeSync.Core.SyncTargets;

public sealed class SyncTargetOptions
{
    /// <summary><c>~/.claude</c> (see <see cref="ClaudeDirectory.Resolve()"/>).</summary>
    public required string ClaudeDir { get; init; }

    public long MaxFileBytes { get; init; } = SyncTargetLimits.MaxFileBytes;

    public ITrackedFileChecker TrackedChecker { get; init; } = new GitTrackedFileChecker();

    /// <summary>Compare paths and folder names case-insensitively (Windows).</summary>
    public bool IgnoreCase { get; init; } = OperatingSystem.IsWindows();
}

/// <summary>
/// Collects the files to sync (spec "同期の対象") and hashes them in the server's form. Read-only:
/// nothing is written, and <see cref="ClaudeDirectory.NeverReadFileNames"/> are never opened
/// (only allow-listed names and folders are visited).
/// </summary>
public sealed class SyncTargetCollector
{
    /// <summary>Folders under <c>~/.claude</c> whose files are all synced (spec 1.1).</summary>
    public static readonly IReadOnlyList<string> UserFolders = ["skills", "agents", "commands", "output-styles", "themes"];

    public const string LocalInstructionsFileName = "CLAUDE.local.md";

    private static readonly string[] SkippedFileSuffixes = [".bak", ".lock"];

    /// <summary>Folders not entered inside the user folders.</summary>
    private static readonly HashSet<string> SkippedUserSubfolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "__pycache__", ".venv",
    };

    private static readonly string[] CloudSyncFolderPrefixes = ["OneDrive", "Dropbox", "Google Drive", "iCloudDrive", "Box"];

    private static readonly EnumerationOptions ListOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private readonly SyncTargetOptions _o;
    private readonly StringComparison _cmp;
    private readonly StringComparer _comparer;
    private int _linksNotFollowed;
    private int _toolSkillFolders;

    private SyncTargetCollector(SyncTargetOptions options)
    {
        _o = options;
        _cmp = options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        _comparer = options.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    public static SyncTargetReport Collect(SyncTargetOptions options, IReadOnlyList<CloneInfo> clones, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clones);
        return new SyncTargetCollector(options).Run(clones, cancellationToken);
    }

    private SyncTargetReport Run(IReadOnlyList<CloneInfo> clones, CancellationToken ct)
    {
        var files = new List<SyncTargetFile>();
        var unlinked = new List<UnlinkedGroup>();

        files.AddRange(CollectUserGlobal());

        // Repositories: hosted remote, readable, not a submodule.
        var repoClones = new Dictionary<CloneInfo, RepositoryClone>();
        foreach (var c in clones)
        {
            if (IsLinked(c))
            {
                repoClones[c] = new RepositoryClone
                {
                    WorkingFolder = c,
                    MemoryFolderName = MemoryFolderName.FromPath(c.Path),
                    Marks = MarksOf(c, clones),
                };
            }
        }

        // Memory folders.
        foreach (var (folder, owner, reason) in AssignMemoryFolders(clones))
        {
            ct.ThrowIfCancellationRequested();
            var memoryDir = Path.Join(_o.ClaudeDir, "projects", folder, "memory");
            if (owner is not null && reason is null)
            {
                var rc = repoClones[owner];
                repoClones[owner] = rc with { MemoryFolderFound = folder };
                files.AddRange(WalkFiles(memoryDir, SkippedUserSubfolders)
                    .Select(f => Describe(f.Full, SyncScope.ProjectMemory, f.Relative, rc.WorkingFolder.Selected!.Normalized.Key, owner.Path)));
            }
            else
            {
                var memFiles = WalkFiles(memoryDir, SkippedUserSubfolders)
                    .Select(f => Describe(f.Full, SyncScope.ProjectMemory, f.Relative, null, owner?.Path))
                    .ToList();
                unlinked.Add(new UnlinkedGroup(SyncScope.ProjectMemory, reason!.Value, folder, owner?.Path, memFiles));
            }
        }

        // CLAUDE.local.md: clones and worktrees alike; never submodules.
        foreach (var c in clones.Where(c => c.Kind != CloneKind.Submodule && c.Error is null))
        {
            ct.ThrowIfCancellationRequested();
            var found = FindLocalInstructions(c.Path);
            if (found.Count == 0)
            {
                continue;
            }

            var key = IsLinked(c) ? c.Selected!.Normalized.Key : null;
            var check = _o.TrackedChecker.Check(c.Path, found.Select(f => f.Relative).ToList());
            var tracked = check.Tracked is null ? null : new HashSet<string>(check.Tracked, _comparer);
            var described = found.Select(f =>
            {
                if (tracked is null)
                {
                    return Listed(f.Full, SyncScope.ProjectLocal, f.Relative, key, c.Path, SkipReason.TrackingUnknown, check.Error);
                }

                return tracked.Contains(f.Relative)
                    ? Listed(f.Full, SyncScope.ProjectLocal, f.Relative, key, c.Path, SkipReason.TrackedByGit, null)
                    : Describe(f.Full, SyncScope.ProjectLocal, f.Relative, key, c.Path);
            }).ToList();

            if (key is not null)
            {
                files.AddRange(described);
            }
            else
            {
                unlinked.Add(new UnlinkedGroup(SyncScope.ProjectLocal, ReasonOf(c), null, c.Path, described));
            }
        }

        // Nested / tool-made working folders: whether to sync them is chosen on the first run (spec 4).
        var marked = repoClones.Values.Where(rc => rc.Marks != CloneMarks.None).Select(rc => rc.WorkingFolder.Path).ToHashSet(_comparer);
        if (marked.Count > 0)
        {
            for (var i = 0; i < files.Count; i++)
            {
                if (files[i].ClonePath is { } cp && marked.Contains(cp))
                {
                    files[i] = files[i] with { NeedsChoice = true };
                }
            }
        }

        files.Sort(CompareFiles);
        var repositories = repoClones.Values
            .GroupBy(rc => rc.WorkingFolder.Selected!.Normalized.Key, StringComparer.Ordinal)
            .Select(g => new SyncRepository(
                g.Key,
                g.First().WorkingFolder.Selected!.Url,
                g.OrderBy(rc => rc.WorkingFolder.Path, _comparer).ToList()))
            .OrderBy(r => r.CanonicalUrl, StringComparer.Ordinal)
            .ToList();
        var divergent = FindDivergent(files);
        unlinked = unlinked
            .OrderBy(u => u.Scope)
            .ThenBy(u => u.Reason)
            .ThenBy(u => u.MemoryFolderName ?? u.ClonePath, _comparer)
            .ToList();

        return new SyncTargetReport
        {
            ClaudeDir = _o.ClaudeDir,
            Files = files,
            Repositories = repositories,
            Unlinked = unlinked,
            Divergent = divergent,
            Plugins = ListPlugins(),
            Summary = Summarize(files, repositories, unlinked, divergent),
        };
    }

    // ------------------------------------------------------------------------------------------
    // User global (spec 1.1, 1.2)

    private IEnumerable<SyncTargetFile> CollectUserGlobal()
    {
        var root = _o.ClaudeDir;
        if (!Directory.Exists(root))
        {
            yield break;
        }

        // Top level: only allow-listed names. Nothing else is opened.
        foreach (var name in ListNames(root, files: true).OrderBy(n => n, StringComparer.Ordinal))
        {
            var full = Path.Join(root, name);
            if (ClaudeDirectory.IsNeverRead(full))
            {
                continue;
            }

            if (name.Equals("CLAUDE.md", _cmp))
            {
                yield return Describe(full, SyncScope.UserGlobal, name, null, null);
            }
            else if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                // Added by the user (e.g. read from CLAUDE.md): chosen on the first run.
                yield return Describe(full, SyncScope.UserGlobal, name, null, null) with { NeedsChoice = true };
            }
            else if (name.Equals("keybindings.json", _cmp))
            {
                yield return Describe(full, SyncScope.UserGlobal, name, null, null);
            }
            else if (name.Equals("settings.json", _cmp))
            {
                yield return Describe(full, SyncScope.UserGlobal, name, null, null, stripMachineKeys: true);
            }
        }

        foreach (var folder in UserFolders)
        {
            var dir = Path.Join(root, folder);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            if (folder == "skills")
            {
                foreach (var f in CollectSkills(dir))
                {
                    yield return f;
                }

                continue;
            }

            foreach (var f in WalkFiles(dir, SkippedUserSubfolders))
            {
                yield return Describe(f.Full, SyncScope.UserGlobal, folder + "/" + f.Relative, null, null);
            }
        }
    }

    /// <summary>
    /// <c>skills/</c>: a skill folder with a marker file (<see cref="FindToolSkillMarker"/>) was installed by a
    /// tool and is listed as <see cref="SkipReason.ToolInstalledSkill"/> without being read (spec 5.1).
    /// <c>skills/synced/</c> is Claude's own sync and is not visited.
    /// </summary>
    private IEnumerable<SyncTargetFile> CollectSkills(string skillsDir)
    {
        foreach (var f in WalkFiles(skillsDir, SkippedUserSubfolders, topLevelSkip: "synced", topLevelFoldersToo: false))
        {
            yield return Describe(f.Full, SyncScope.UserGlobal, "skills/" + f.Relative, null, null);
        }

        foreach (var name in ListNames(skillsDir, files: false).OrderBy(n => n, StringComparer.Ordinal))
        {
            if (name.Equals("synced", _cmp) || SkippedUserSubfolders.Contains(name))
            {
                continue;
            }

            var skillDir = Path.Join(skillsDir, name);
            var marker = FindToolSkillMarker(skillDir);
            if (marker is not null)
            {
                _toolSkillFolders++;
            }

            foreach (var f in WalkFiles(skillDir, SkippedUserSubfolders))
            {
                var rel = "skills/" + name + "/" + f.Relative;
                yield return marker is null
                    ? Describe(f.Full, SyncScope.UserGlobal, rel, null, null)
                    : Listed(f.Full, SyncScope.UserGlobal, rel, null, null, SkipReason.ToolInstalledSkill, marker);
            }
        }
    }

    /// <summary>
    /// Dot files that are common in a hand-made skill folder and therefore not taken as a tool's marker.
    /// </summary>
    public static readonly IReadOnlySet<string> OrdinarySkillDotFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", ".gitattributes", ".gitkeep", ".keep", ".DS_Store", ".editorconfig", ".prettierrc",
        ".prettierignore", ".npmignore", ".eslintrc", ".env.example", ".python-version", ".nvmrc",
    };

    /// <summary>
    /// The marker file a tool leaves in a skill folder it installed (e.g. <c>.aws-skill-metadata</c>,
    /// <c>.mt-owned</c>): a file directly in the folder whose name starts with <c>.</c> and is not one of
    /// <see cref="OrdinarySkillDotFiles"/>. Null for a hand-made skill. Only names are looked at.
    /// </summary>
    public static string? FindToolSkillMarker(string skillDir) =>
        ListNames(skillDir, files: true)
            .Where(n => n.Length > 1 && n[0] == '.' && !OrdinarySkillDotFiles.Contains(n) && !ClaudeDirectory.IsNeverRead(n))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();

    private PluginListing ListPlugins()
    {
        var dir = Path.Join(_o.ClaudeDir, "plugins");
        var marketplaces = new List<PluginMarketplace>();
        var installed = new List<InstalledPlugin>();
        var errors = new List<string>();

        var known = Path.Join(dir, "known_marketplaces.json");
        if (File.Exists(known))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(known));
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    marketplaces.Add(new PluginMarketplace(p.Name, MarketplaceSource(p.Value)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                errors.Add($"known_marketplaces.json: {ex.GetType().Name}");
            }
        }

        var inst = Path.Join(dir, "installed_plugins.json");
        if (File.Exists(inst))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(inst));
                var plugins = doc.RootElement.TryGetProperty("plugins", out var pl) ? pl : doc.RootElement;
                foreach (var p in plugins.EnumerateObject())
                {
                    var entry = p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0 ? p.Value[0] : p.Value;
                    string? version = entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                    installed.Add(new InstalledPlugin(p.Name, version));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                errors.Add($"installed_plugins.json: {ex.GetType().Name}");
            }
        }

        return new PluginListing(
            marketplaces.OrderBy(m => m.Name, StringComparer.Ordinal).ToList(),
            installed.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
            errors);
    }

    private static string? MarketplaceSource(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("source", out var s) || s.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var kind = s.TryGetProperty("source", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        string? Str(string name) => s.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        return kind switch
        {
            "github" when Str("repo") is { } repo => $"github:{repo}",
            "git" or "url" when Str("url") is { } url => $"{kind}:{RemoteUrlNormalizer.Normalize(url).RedactedUrl}",

            // A local folder is machine specific: its path is not shown.
            _ => kind,
        };
    }

    // ------------------------------------------------------------------------------------------
    // Memory folders

    /// <summary>
    /// Every <c>projects/&lt;name&gt;/memory</c> folder, with the working folder it belongs to.
    /// Reason null = linked to <c>owner</c>'s repository.
    /// </summary>
    private List<(string Folder, CloneInfo? Owner, UnlinkedReason? Reason)> AssignMemoryFolders(IReadOnlyList<CloneInfo> clones)
    {
        var projects = Path.Join(_o.ClaudeDir, "projects");
        var result = new List<(string, CloneInfo?, UnlinkedReason?)>();
        if (!Directory.Exists(projects))
        {
            return result;
        }

        var folders = ListNames(projects, files: false)
            .Where(n => Directory.Exists(Path.Join(projects, n, "memory")))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var byKey = new Dictionary<string, List<CloneInfo>>(_comparer);
        foreach (var c in clones)
        {
            var key = MemoryFolderName.LookupKey(MemoryFolderName.FromPath(c.Path));
            if (!byKey.TryGetValue(key, out var list))
            {
                byKey[key] = list = [];
            }

            list.Add(c);
        }

        foreach (var folder in folders)
        {
            var claimers = byKey.TryGetValue(MemoryFolderName.LookupKey(folder), out var l)
                ? l.Where(c => MemoryFolderName.Matches(folder, c.Path, _o.IgnoreCase)).ToList()
                : [];
            var owners = claimers.Where(c => c.Kind is not (CloneKind.Worktree or CloneKind.Submodule)).ToList();
            if (owners.Count == 1)
            {
                var owner = owners[0];
                result.Add((folder, owner, IsLinked(owner) ? null : ReasonOf(owner)));
            }
            else if (owners.Count > 1)
            {
                result.Add((folder, null, UnlinkedReason.NameCollision));
            }
            else if (claimers.FirstOrDefault(c => c.Kind == CloneKind.Worktree) is { } wt)
            {
                result.Add((folder, wt, UnlinkedReason.Worktree));
            }
            else if (claimers.FirstOrDefault(c => c.Kind == CloneKind.Submodule) is { } sub)
            {
                result.Add((folder, sub, UnlinkedReason.Submodule));
            }
            else if (clones
                .Where(c => c.Kind != CloneKind.Submodule)
                .Select(c => (Clone: c, Prefix: MemoryFolderName.FromPath(c.Path) + "-"))
                .Where(x => folder.StartsWith(x.Prefix, _cmp))
                .OrderByDescending(x => x.Prefix.Length)
                .FirstOrDefault() is { Clone: not null } inside)
            {
                // Claude Code was opened in a subfolder of a working folder.
                result.Add((folder, inside.Clone, UnlinkedReason.InsideClone));
            }
            else
            {
                result.Add((folder, null, UnlinkedReason.NoCloneFound));
            }
        }

        return result;
    }

    private static bool IsLinked(CloneInfo c) =>
        c.Error is null && c.Kind != CloneKind.Submodule && c.Selected?.Normalized.Kind == RemoteKeyKind.Hosted;

    private static UnlinkedReason ReasonOf(CloneInfo c) => c switch
    {
        { Kind: CloneKind.Submodule } => UnlinkedReason.Submodule,
        { Error: not null } => UnlinkedReason.CloneUnreadable,
        { Selected: null } => UnlinkedReason.NoRemote,
        { Selected.Normalized.Kind: RemoteKeyKind.LocalPath } => UnlinkedReason.LocalPathRemote,
        _ => UnlinkedReason.UnparsableRemote,
    };

    // ------------------------------------------------------------------------------------------
    // CLAUDE.local.md in a working folder

    private List<(string Full, string Relative)> FindLocalInstructions(string workDir)
    {
        var found = new List<(string, string)>();
        var stack = new Stack<(string Dir, string Rel)>();
        stack.Push((workDir, string.Empty));
        while (stack.Count > 0)
        {
            var (dir, rel) = stack.Pop();
            List<Entry> entries;
            try
            {
                entries = List(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            // A nested working folder (clone, worktree, submodule) is handled on its own.
            if (rel.Length > 0 && entries.Any(e => e.Name == ".git"))
            {
                continue;
            }

            foreach (var e in entries)
            {
                var childRel = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (!e.IsDirectory)
                {
                    if (e.Name.Equals(LocalInstructionsFileName, _cmp))
                    {
                        found.Add((Path.Join(dir, e.Name), childRel));
                    }

                    continue;
                }

                if (e.IsReparsePoint)
                {
                    _linksNotFollowed++;
                    continue;
                }

                if (CloneScanner.DefaultSkipNames.Contains(e.Name, StringComparer.OrdinalIgnoreCase) ||
                    childRel.Equals(".claude/worktrees", _cmp))
                {
                    continue;
                }

                stack.Push((Path.Join(dir, e.Name), childRel));
            }
        }

        found.Sort((a, b) => string.CompareOrdinal(a.Item2, b.Item2));
        return found;
    }

    // ------------------------------------------------------------------------------------------
    // Marks on working folders (nested / tool-made: handling chosen on the first run)

    private CloneMarks MarksOf(CloneInfo c, IReadOnlyList<CloneInfo> all)
    {
        var marks = CloneMarks.None;
        if (all.Any(o => !ReferenceEquals(o, c) && IsUnder(c.Path, o.Path)))
        {
            marks |= CloneMarks.Nested;
        }

        var root = Path.GetPathRoot(c.Path) ?? string.Empty;
        var parent = Path.GetDirectoryName(c.Path) ?? string.Empty;
        var ancestors = parent.Length > root.Length
            ? parent[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            : [];
        if (ancestors.Any(s => s.StartsWith('.')))
        {
            marks |= CloneMarks.UnderHiddenFolder;
        }

        if (ancestors.Any(s => CloudSyncFolderPrefixes.Any(p => s.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
                (s.Length == p.Length || s[p.Length] is ' ' or '-' or '(' or '.'))))
        {
            marks |= CloneMarks.UnderCloudSyncFolder;
        }

        return marks;
    }

    private bool IsUnder(string path, string ancestor)
    {
        var a = ancestor.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.Length > a.Length + 1
            && path.StartsWith(a, _cmp)
            && (path[a.Length] == Path.DirectorySeparatorChar || path[a.Length] == Path.AltDirectorySeparatorChar);
    }

    // ------------------------------------------------------------------------------------------
    // Reading one file

    private SyncTargetFile Describe(string fullPath, SyncScope scope, string rel, string? url, string? clone, bool stripMachineKeys = false)
    {
        // Callers only pass allow-listed names; this is the last line of defence.
        if (ClaudeDirectory.IsNeverRead(fullPath))
        {
            throw new InvalidOperationException("Refusing to read a credentials / account file.");
        }

        long size;
        try
        {
            size = new FileInfo(fullPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Listed(fullPath, scope, rel, url, clone, SkipReason.Unreadable, ex.GetType().Name);
        }

        var file = new SyncTargetFile
        {
            Scope = scope, CanonicalUrl = url, RelativePath = rel, FullPath = fullPath, ClonePath = clone, Size = size,
        };
        if (size > _o.MaxFileBytes)
        {
            return file with { Skip = SkipReason.TooLarge };
        }

        byte[] raw;
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > _o.MaxFileBytes)
            {
                return file with { Size = fs.Length, Skip = SkipReason.TooLarge };
            }

            raw = new byte[fs.Length];
            fs.ReadExactly(raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return file with { Skip = SkipReason.Unreadable, SkipDetail = ex.GetType().Name };
        }

        var n = ContentNormalizer.Normalize(raw);
        file = file with
        {
            Size = raw.Length,
            IsText = n.IsText,
            HasBom = n.IsText ? n.HasBom : null,
            LineEnding = n.IsText ? n.LineEnding : null,
        };
        if (!n.IsText)
        {
            return file with { Skip = SkipReason.NotText, ContentHash = n.Hash, NormalizedSize = n.Bytes.Length };
        }

        var bytes = n.Bytes;
        IReadOnlyList<string> removed = [];
        if (stripMachineKeys)
        {
            try
            {
                bytes = SettingsJsonFilter.RemoveTopLevelKeys(bytes, SettingsJsonFilter.MachineSpecificKeys, out removed);
            }
            catch (JsonException ex)
            {
                return file with { Skip = SkipReason.InvalidJson, SkipDetail = ex.Message };
            }
        }

        return file with
        {
            ContentHash = ReferenceEquals(bytes, n.Bytes) ? n.Hash : ContentNormalizer.HashHex(bytes),
            NormalizedSize = bytes.Length,
            RemovedKeys = removed,
        };
    }

    /// <summary>A file listed without reading its content.</summary>
    private static SyncTargetFile Listed(string fullPath, SyncScope scope, string rel, string? url, string? clone, SkipReason skip, string? detail)
    {
        long size = 0;
        try
        {
            size = new FileInfo(fullPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return new SyncTargetFile
        {
            Scope = scope, CanonicalUrl = url, RelativePath = rel, FullPath = fullPath, ClonePath = clone,
            Size = size, Skip = skip, SkipDetail = detail,
        };
    }

    // ------------------------------------------------------------------------------------------
    // Divergence and summary

    private List<DivergentPath> FindDivergent(IReadOnlyList<SyncTargetFile> files) =>
        files
            .Where(f => f.CanonicalUrl is not null && f.WouldSend && f.ContentHash is not null)
            .GroupBy(f => (f.Scope, f.CanonicalUrl!, f.RelativePath))
            .Where(g => g.Select(f => f.ClonePath).Distinct(_comparer).Count() > 1)
            .Select(g => new DivergentPath(
                g.Key.Item1,
                g.Key.Item2,
                g.Key.RelativePath,
                g.Select(f => f.ContentHash).Distinct(StringComparer.Ordinal).Count(),
                g.ToList()))
            .Where(d => d.DistinctContents > 1)
            .OrderBy(d => d.Scope)
            .ThenBy(d => d.CanonicalUrl, StringComparer.Ordinal)
            .ThenBy(d => d.RelativePath, StringComparer.Ordinal)
            .ToList();

    private SyncTargetSummary Summarize(
        IReadOnlyList<SyncTargetFile> files,
        IReadOnlyList<SyncRepository> repositories,
        IReadOnlyList<UnlinkedGroup> unlinked,
        IReadOnlyList<DivergentPath> divergent)
    {
        var all = files.Concat(unlinked.SelectMany(u => u.Files)).ToList();
        var send = files.Where(f => f.WouldSend).ToList();
        return new SyncTargetSummary(
            Files: all.Count,
            TotalBytes: all.Sum(f => f.Size),
            FilesToSend: send.Count,
            BytesToSend: send.Sum(f => f.NormalizedSize ?? f.Size),
            UserGlobalFiles: files.Count(f => f.Scope == SyncScope.UserGlobal),
            ProjectMemoryFiles: files.Count(f => f.Scope == SyncScope.ProjectMemory),
            ProjectLocalFiles: files.Count(f => f.Scope == SyncScope.ProjectLocal),
            Repositories: repositories.Count,
            RepositoryClones: repositories.Sum(r => r.Clones.Count),
            DivergentPaths: divergent.Count,
            UnlinkedGroups: unlinked.Count,
            UnlinkedFiles: unlinked.Sum(u => u.Files.Count),
            TooLarge: all.Count(f => f.Skip == SkipReason.TooLarge),
            NotText: all.Count(f => f.Skip == SkipReason.NotText),
            OtherSkipped: all.Count(f => f.Skip is not (SkipReason.None or SkipReason.TooLarge or SkipReason.NotText or SkipReason.ToolInstalledSkill)),
            ToolInstalledSkills: all.Count(f => f.Skip == SkipReason.ToolInstalledSkill),
            ToolInstalledSkillFolders: _toolSkillFolders,
            NeedsChoice: all.Count(f => f.NeedsChoice),
            MarkedClones: repositories.Sum(r => r.Clones.Count(c => c.Marks != CloneMarks.None)),
            LinksNotFollowed: _linksNotFollowed);
    }

    private int CompareFiles(SyncTargetFile a, SyncTargetFile b)
    {
        var c = a.Scope.CompareTo(b.Scope);
        if (c == 0)
        {
            c = string.CompareOrdinal(a.CanonicalUrl, b.CanonicalUrl);
        }

        if (c == 0)
        {
            c = string.CompareOrdinal(a.RelativePath, b.RelativePath);
        }

        return c != 0 ? c : _comparer.Compare(a.ClonePath, b.ClonePath);
    }

    // ------------------------------------------------------------------------------------------
    // File system helpers (symbolic links / junctions to folders are not followed)

    /// <param name="topLevelFoldersToo">False: only the files directly in <paramref name="root"/> (no folder is entered).</param>
    private IEnumerable<(string Full, string Relative)> WalkFiles(string root, IReadOnlySet<string> skipFolders, string? topLevelSkip = null, bool topLevelFoldersToo = true)
    {
        var stack = new Stack<(string Dir, string Rel)>();
        stack.Push((root, string.Empty));
        var result = new List<(string, string)>();
        while (stack.Count > 0)
        {
            var (dir, rel) = stack.Pop();
            List<Entry> entries;
            try
            {
                entries = List(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            foreach (var e in entries)
            {
                var childRel = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (e.IsDirectory)
                {
                    if (e.IsReparsePoint)
                    {
                        _linksNotFollowed++;
                    }
                    else if (!skipFolders.Contains(e.Name)
                        && !(rel.Length == 0 && topLevelSkip is not null && e.Name.Equals(topLevelSkip, _cmp))
                        && (rel.Length > 0 || topLevelFoldersToo))
                    {
                        stack.Push((Path.Join(dir, e.Name), childRel));
                    }

                    continue;
                }

                if (ClaudeDirectory.IsNeverRead(e.Name) ||
                    SkippedFileSuffixes.Any(s => e.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                result.Add((Path.Join(dir, e.Name), childRel));
            }
        }

        result.Sort((a, b) => string.CompareOrdinal(a.Item2, b.Item2));
        return result;
    }

    private static List<string> ListNames(string dir, bool files)
    {
        try
        {
            return List(dir).Where(e => e.IsDirectory != files && !(e.IsDirectory && e.IsReparsePoint)).Select(e => e.Name).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }

    private static List<Entry> List(string dir) =>
        new FileSystemEnumerable<Entry>(
            dir,
            (ref FileSystemEntry fe) => new Entry(
                fe.FileName.ToString(),
                fe.IsDirectory,
                (fe.Attributes & FileAttributes.ReparsePoint) != 0),
            ListOptions).ToList();

    private readonly record struct Entry(string Name, bool IsDirectory, bool IsReparsePoint);
}
