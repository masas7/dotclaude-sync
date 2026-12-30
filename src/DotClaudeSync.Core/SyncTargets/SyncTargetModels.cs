using DotClaudeSync.Core.Git;

namespace DotClaudeSync.Core.SyncTargets;

/// <summary>Where <see cref="SyncTargetFile.RelativePath"/> starts (same names as the API's <c>SyncScope</c>).</summary>
public enum SyncScope
{
    /// <summary>From <c>~/.claude</c>. No repository.</summary>
    UserGlobal,

    /// <summary>From the clone's memory folder (<c>~/.claude/projects/&lt;name&gt;/memory</c>).</summary>
    ProjectMemory,

    /// <summary>From the clone's working folder.</summary>
    ProjectLocal,
}

/// <summary>Why a listed file would not be sent.</summary>
public enum SkipReason
{
    None,

    /// <summary>Bigger than <see cref="SyncTargetLimits.MaxFileBytes"/>. Not read.</summary>
    TooLarge,

    /// <summary>Not UTF-8 text (or contains NUL).</summary>
    NotText,

    /// <summary><c>settings.json</c> that is not a JSON object.</summary>
    InvalidJson,

    /// <summary>Could not be read (locked, access denied, vanished).</summary>
    Unreadable,

    /// <summary>Tracked by git: git carries it.</summary>
    TrackedByGit,

    /// <summary>Could not ask git whether it is tracked.</summary>
    TrackingUnknown,

    /// <summary>
    /// In a skill folder installed by a tool (it has a marker file such as <c>.aws-skill-metadata</c>; spec 5.1).
    /// The tool installs it again on each machine. Not read.
    /// </summary>
    ToolInstalledSkill,
}

/// <summary>Marks on a working folder whose handling is chosen on the first run (spec 4: undecided).</summary>
[Flags]
public enum CloneMarks
{
    None = 0,

    /// <summary>Inside another working folder.</summary>
    Nested = 1,

    /// <summary>Below a hidden folder (name starting with <c>.</c>): usually made by a tool (plugin marketplaces, editor caches …).</summary>
    UnderHiddenFolder = 2,

    /// <summary>Below a cloud-synced folder (OneDrive, Dropbox …).</summary>
    UnderCloudSyncFolder = 4,
}

public static class SyncTargetLimits
{
    /// <summary>Files bigger than this are listed but not read nor sent.</summary>
    public const long MaxFileBytes = 1024 * 1024;
}

/// <summary>One file that is (or would be) synced.</summary>
public sealed record SyncTargetFile
{
    public required SyncScope Scope { get; init; }

    /// <summary>Canonical URL of the repository; null for <see cref="SyncScope.UserGlobal"/> and unlinked files.</summary>
    public string? CanonicalUrl { get; init; }

    /// <summary>Relative to the scope's base folder, separated by <c>/</c>.</summary>
    public required string RelativePath { get; init; }

    public required string FullPath { get; init; }

    /// <summary>Working folder the file belongs to (project scopes), or null.</summary>
    public string? ClonePath { get; init; }

    /// <summary>Size on disk in bytes.</summary>
    public long Size { get; init; }

    /// <summary>Size of the normalized bytes the hash is taken of; null when not read.</summary>
    public long? NormalizedSize { get; init; }

    /// <summary>Lower-case hex SHA-256 of the normalized content; null when not read.</summary>
    public string? ContentHash { get; init; }

    public bool? IsText { get; init; }

    public LineEnding? LineEnding { get; init; }

    public bool? HasBom { get; init; }

    public SkipReason Skip { get; init; }

    /// <summary>Detail for <see cref="Skip"/> (e.g. the git error).</summary>
    public string? SkipDetail { get; init; }

    /// <summary>
    /// The user chooses on the first run whether to sync it: user-added md directly under <c>~/.claude</c>,
    /// and files of nested / tool-made working folders (<see cref="CloneMarks"/>).
    /// </summary>
    public bool NeedsChoice { get; init; }

    /// <summary>Top-level keys removed before hashing (<c>settings.json</c>).</summary>
    public IReadOnlyList<string> RemovedKeys { get; init; } = [];

    public bool WouldSend => Skip == SkipReason.None;
}

/// <summary>A working folder of a repository.</summary>
public sealed record RepositoryClone
{
    public required CloneInfo WorkingFolder { get; init; }

    /// <summary>The API's <c>cloneKind</c>: a separate-gitdir clone is a <see cref="CloneKind.Clone"/>.</summary>
    public CloneKind ApiCloneKind => WorkingFolder.Kind == CloneKind.Worktree ? CloneKind.Worktree : CloneKind.Clone;

    /// <summary>The name Claude Code would use under <c>~/.claude/projects/</c>.</summary>
    public required string MemoryFolderName { get; init; }

    /// <summary>The existing folder with a <c>memory</c> folder, if any (never for a worktree).</summary>
    public string? MemoryFolderFound { get; init; }

    public CloneMarks Marks { get; init; }
}

/// <summary>Working folders that share one canonical URL.</summary>
public sealed record SyncRepository(string CanonicalUrl, string DisplayUrl, IReadOnlyList<RepositoryClone> Clones);

public enum UnlinkedReason
{
    /// <summary>The working folder has no remote.</summary>
    NoRemote,

    /// <summary>The remote is a local path.</summary>
    LocalPathRemote,

    UnparsableRemote,

    /// <summary>The working folder's git data could not be read.</summary>
    CloneUnreadable,

    /// <summary>A worktree's own memory folder (Claude Code shares the original repository's memory).</summary>
    Worktree,

    Submodule,

    /// <summary>Two or more working folders give the same folder name.</summary>
    NameCollision,

    /// <summary>
    /// The name looks like a subfolder of a working folder (Claude Code was opened there). Which subfolder
    /// cannot be told for sure, because the name cannot be turned back into a path.
    /// </summary>
    InsideClone,

    /// <summary>No working folder found for the memory folder (not searched, deleted, or not a git folder).</summary>
    NoCloneFound,
}

/// <summary>Files that belong to no repository.</summary>
public sealed record UnlinkedGroup(
    SyncScope Scope,
    UnlinkedReason Reason,
    string? MemoryFolderName,
    string? ClonePath,
    IReadOnlyList<SyncTargetFile> Files);

/// <summary>Plugins: listed only, never sent as files (spec 1.2).</summary>
/// <param name="Marketplaces">Name and source (e.g. <c>github:owner/repo</c>); never the local install path.</param>
/// <param name="Installed">Plugin ids (<c>name@marketplace</c>) with versions when known.</param>
/// <param name="Errors">Files that could not be read.</param>
public sealed record PluginListing(
    IReadOnlyList<PluginMarketplace> Marketplaces,
    IReadOnlyList<InstalledPlugin> Installed,
    IReadOnlyList<string> Errors);

public sealed record PluginMarketplace(string Name, string? Source);

public sealed record InstalledPlugin(string Id, string? Version);

/// <summary>One path of a repository whose content differs between working folders.</summary>
public sealed record DivergentPath(
    SyncScope Scope,
    string CanonicalUrl,
    string RelativePath,
    int DistinctContents,
    IReadOnlyList<SyncTargetFile> Files);

public sealed record SyncTargetSummary(
    int Files,
    long TotalBytes,
    int FilesToSend,
    long BytesToSend,
    int UserGlobalFiles,
    int ProjectMemoryFiles,
    int ProjectLocalFiles,
    int Repositories,
    int RepositoryClones,
    int DivergentPaths,
    int UnlinkedGroups,
    int UnlinkedFiles,
    int TooLarge,
    int NotText,
    int OtherSkipped,
    int ToolInstalledSkills,
    int ToolInstalledSkillFolders,
    int NeedsChoice,
    int MarkedClones,
    int LinksNotFollowed);

/// <summary>Everything <see cref="SyncTargetCollector"/> found.</summary>
public sealed record SyncTargetReport
{
    public required string ClaudeDir { get; init; }

    /// <summary>User-global and repository files (not the unlinked ones).</summary>
    public required IReadOnlyList<SyncTargetFile> Files { get; init; }

    public required IReadOnlyList<SyncRepository> Repositories { get; init; }

    public required IReadOnlyList<UnlinkedGroup> Unlinked { get; init; }

    public required IReadOnlyList<DivergentPath> Divergent { get; init; }

    public required PluginListing Plugins { get; init; }

    public required SyncTargetSummary Summary { get; init; }
}
