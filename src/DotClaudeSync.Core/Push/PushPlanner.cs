using DotClaudeSync.Core.Api;
using DotClaudeSync.Core.Config;
using DotClaudeSync.Core.Git;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Core.Push;

/// <summary>Why a file found on this machine is not sent.</summary>
public enum PushSkipKind
{
    /// <summary>In a skill folder a tool installed (spec 5.1).</summary>
    ToolInstalledSkill,

    /// <summary>"Chosen on the first run" and not chosen yet (spec 4, 5.3).</summary>
    NotChosen,

    /// <summary>The user chose not to sync it.</summary>
    ChosenNotToSync,

    /// <summary>Memory whose working folder is gone (spec 5.2).</summary>
    MemoryWithoutFolder,

    /// <summary><c>CLAUDE.local.md</c> whose tracking git could not tell (no git on this machine, spec 5.7).</summary>
    TrackingUnknown,

    /// <summary>The working folder's remote is a local path (spec 5).</summary>
    LocalPathRemote,

    TrackedByGit,

    TooLarge,

    NotText,

    InvalidJson,

    Unreadable,

    /// <summary>A worktree's own memory folder (shared with the original repository).</summary>
    WorktreeMemory,

    Submodule,

    /// <summary>No remote, unreadable remote / git data, or two working folders give the same memory folder name.</summary>
    OtherUnlinked,

    /// <summary>The server did not return an ID for the working folder (API-REPO01).</summary>
    NoCloneId,

    /// <summary>The server answered 413 for this file alone.</summary>
    RejectedAsTooLarge,
}

public enum UploadKind
{
    /// <summary>Not known to this machine yet (<c>baseVersionNo</c> 0).</summary>
    New,

    Changed,

    /// <summary>Came back after this machine had sent its deletion.</summary>
    Recreated,

    /// <summary>Was synced and is gone now: sent as a tombstone.</summary>
    Deleted,
}

/// <summary>Why a file that is gone was not taken as deleted.</summary>
public enum KeptReason
{
    /// <summary>The working folder was not found this time (moved, deleted, disk not connected, not chosen anymore).</summary>
    CloneNotFound,

    /// <summary>Nothing at all was found for that clone and scope (or for <c>~/.claude</c>): the folder itself looks gone.</summary>
    ScopeEmpty,
}

/// <summary>One file to send.</summary>
/// <param name="File">Null for <see cref="UploadKind.Deleted"/>.</param>
/// <param name="Previous">What this machine knew about it, or null.</param>
/// <param name="LocalPath">The working folder (project scopes).</param>
public sealed record PlannedUpload(
    UploadKind Kind,
    FileKey Key,
    int BaseVersionNo,
    SyncTargetFile? File,
    FileSyncState? Previous,
    string? CanonicalUrl,
    string? LocalPath);

public sealed record KeptDeletion(FileSyncState Entry, KeptReason Reason);

public sealed record PushPlan(
    IReadOnlyList<PlannedUpload> Uploads,
    int Unchanged,
    int PendingConflicts,
    IReadOnlyDictionary<PushSkipKind, int> Skipped,
    IReadOnlyList<KeptDeletion> KeptDeletions);

/// <summary>Decides what <c>push</c> sends. No I/O except <see cref="Directory.Exists"/> on working folders.</summary>
public static class PushPlanner
{
    /// <summary>
    /// The working folders sent with API-REPO01: those of linked repositories (hosted remote, not a submodule),
    /// except nested / tool-made ones the user has not chosen to sync.
    /// </summary>
    public static IReadOnlyList<CloneReportItem> ClonesToReport(SyncTargetReport report, SyncChoices? choices, bool ignoreCase)
    {
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var chosen = ToLookup(choices?.Clones, comparer);
        var items = new List<CloneReportItem>();
        foreach (var repo in report.Repositories)
        {
            foreach (var c in repo.Clones)
            {
                if (c.Marks != CloneMarks.None && !(chosen.TryGetValue(c.WorkingFolder.Path, out var yes) && yes))
                {
                    continue;
                }

                items.Add(new CloneReportItem(
                    repo.CanonicalUrl,
                    c.WorkingFolder.Selected?.Normalized.RedactedUrl ?? repo.CanonicalUrl,
                    c.WorkingFolder.Path,
                    c.MemoryFolderName,
                    c.ApiCloneKind == CloneKind.Worktree ? ApiCloneKind.Worktree : ApiCloneKind.Clone));
            }
        }

        return items;
    }

    /// <param name="mapping">Working folder path → the server's IDs (null when not reported).</param>
    /// <param name="state">What this machine knows (already filtered to this server and device).</param>
    /// <param name="allowUnmapped">
    /// Dry run: a working folder the server has not given IDs for yet is planned as new (its files with
    /// <c>baseVersionNo</c> 0) instead of being skipped.
    /// </param>
    public static PushPlan Plan(
        SyncTargetReport report,
        Func<string, CloneMapping?> mapping,
        IReadOnlyList<FileSyncState> state,
        SyncChoices? choices,
        bool ignoreCase,
        bool allowUnmapped)
    {
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var chosenUserFiles = ToLookup(choices?.UserFiles, comparer);
        var chosenClones = ToLookup(choices?.Clones, comparer);
        var markedClones = report.Repositories.SelectMany(r => r.Clones)
            .Where(c => c.Marks != CloneMarks.None)
            .Select(c => c.WorkingFolder.Path)
            .ToHashSet(comparer);

        var known = new Dictionary<FileKey, FileSyncState>();
        foreach (var e in state)
        {
            known[e.Key] = e;
        }

        var skipped = new Dictionary<PushSkipKind, int>();
        void Skip(PushSkipKind kind, int n = 1)
        {
            if (n > 0)
            {
                skipped[kind] = skipped.GetValueOrDefault(kind) + n;
            }
        }

        // Clones found this time, with the server's IDs.
        var currentClones = new Dictionary<string, CloneMapping>(StringComparer.Ordinal);
        foreach (var c in report.Repositories.SelectMany(r => r.Clones))
        {
            if (mapping(c.WorkingFolder.Path) is { } m)
            {
                currentClones[m.DeviceRepositoryId] = m;
            }
        }

        var present = new HashSet<FileKey>();
        var presentPerClone = new Dictionary<(string DeviceRepositoryId, SyncScope Scope), int>();
        var userGlobalPresent = 0;
        var uploads = new List<PlannedUpload>();
        var unchanged = 0;
        var pendingConflicts = 0;

        foreach (var f in report.Files)
        {
            FileKey? key = null;
            CloneMapping? m = null;
            if (f.Scope == SyncScope.UserGlobal)
            {
                key = new FileKey(SyncScope.UserGlobal, null, null, f.RelativePath);
                userGlobalPresent++;
            }
            else if (f.ClonePath is not null && mapping(f.ClonePath) is { } found)
            {
                m = found;
                key = new FileKey(f.Scope, m.RepositoryId, m.DeviceRepositoryId, f.RelativePath);
                presentPerClone[(m.DeviceRepositoryId, f.Scope)] = presentPerClone.GetValueOrDefault((m.DeviceRepositoryId, f.Scope)) + 1;
            }

            if (key is { } k)
            {
                present.Add(k);
            }

            if (f.Skip != SkipReason.None)
            {
                Skip(SkipKindOf(f.Skip));
                continue;
            }

            if (f.NeedsChoice)
            {
                var lookup = f.Scope == SyncScope.UserGlobal ? chosenUserFiles : chosenClones;
                var name = f.Scope == SyncScope.UserGlobal ? f.RelativePath : f.ClonePath ?? string.Empty;
                if (!lookup.TryGetValue(name, out var yes))
                {
                    Skip(PushSkipKind.NotChosen);
                    continue;
                }

                if (!yes)
                {
                    Skip(PushSkipKind.ChosenNotToSync);
                    continue;
                }
            }
            else if (f.ClonePath is not null && markedClones.Contains(f.ClonePath) && !chosenClones.ContainsKey(f.ClonePath))
            {
                Skip(PushSkipKind.NotChosen);
                continue;
            }

            if (key is null)
            {
                if (!allowUnmapped)
                {
                    Skip(PushSkipKind.NoCloneId);
                    continue;
                }

                // Dry run, clone not registered yet: everything in it is new.
                uploads.Add(new PlannedUpload(UploadKind.New, new FileKey(f.Scope, null, null, f.RelativePath), 0, f, null, f.CanonicalUrl, f.ClonePath));
                continue;
            }

            var prev = known.GetValueOrDefault(key.Value);
            if (prev is null)
            {
                uploads.Add(new PlannedUpload(UploadKind.New, key.Value, 0, f, null, f.CanonicalUrl, f.ClonePath));
            }
            else if (prev.IsTombstone)
            {
                uploads.Add(new PlannedUpload(UploadKind.Recreated, key.Value, prev.VersionNo, f, prev, f.CanonicalUrl, f.ClonePath));
            }
            else if (string.Equals(prev.ContentHash, f.ContentHash, StringComparison.Ordinal))
            {
                unchanged++;
                if (prev.ConflictId is not null)
                {
                    pendingConflicts++;
                }
            }
            else
            {
                uploads.Add(new PlannedUpload(UploadKind.Changed, key.Value, prev.VersionNo, f, prev, f.CanonicalUrl, f.ClonePath));
            }
        }

        foreach (var u in report.Unlinked)
        {
            Skip(u.Reason switch
            {
                UnlinkedReason.InsideClone => PushSkipKind.NotChosen,
                UnlinkedReason.NoCloneFound => PushSkipKind.MemoryWithoutFolder,
                UnlinkedReason.LocalPathRemote => PushSkipKind.LocalPathRemote,
                UnlinkedReason.Worktree => PushSkipKind.WorktreeMemory,
                UnlinkedReason.Submodule => PushSkipKind.Submodule,
                _ => PushSkipKind.OtherUnlinked,
            }, u.Files.Count);
        }

        // Deletions: known, not deleted yet, and not found anywhere this time (whatever its skip state).
        var kept = new List<KeptDeletion>();
        foreach (var e in state.Where(e => !e.IsTombstone && !present.Contains(e.Key)).OrderBy(e => e.Scope).ThenBy(e => e.RelativePath, StringComparer.Ordinal))
        {
            KeptReason? reason = null;
            string? localPath = null;
            if (e.Scope == SyncScope.UserGlobal)
            {
                // ~/.claude missing, moved (CLAUDE_CONFIG_DIR) or empty: not a deletion.
                if (userGlobalPresent == 0)
                {
                    reason = KeptReason.ScopeEmpty;
                }
            }
            else if (e.DeviceRepositoryId is null || !currentClones.TryGetValue(e.DeviceRepositoryId, out var clone))
            {
                reason = KeptReason.CloneNotFound;
            }
            else
            {
                localPath = clone.LocalPath;
                if (!Directory.Exists(clone.LocalPath))
                {
                    reason = KeptReason.CloneNotFound;
                }
                else if (e.Scope == SyncScope.ProjectMemory && presentPerClone.GetValueOrDefault((e.DeviceRepositoryId, e.Scope)) == 0)
                {
                    // The memory folder is gone or empty (Claude Code never empties it by itself).
                    reason = KeptReason.ScopeEmpty;
                }
            }

            if (reason is { } r)
            {
                kept.Add(new KeptDeletion(e, r));
            }
            else
            {
                uploads.Add(new PlannedUpload(UploadKind.Deleted, e.Key, e.VersionNo, null, e, e.CanonicalUrl, localPath));
            }
        }

        return new PushPlan(uploads, unchanged, pendingConflicts, skipped, kept);
    }

    public static PushSkipKind SkipKindOf(SkipReason r) => r switch
    {
        SkipReason.ToolInstalledSkill => PushSkipKind.ToolInstalledSkill,
        SkipReason.TooLarge => PushSkipKind.TooLarge,
        SkipReason.NotText => PushSkipKind.NotText,
        SkipReason.InvalidJson => PushSkipKind.InvalidJson,
        SkipReason.TrackedByGit => PushSkipKind.TrackedByGit,
        SkipReason.TrackingUnknown => PushSkipKind.TrackingUnknown,
        _ => PushSkipKind.Unreadable,
    };

    private static Dictionary<string, T> ToLookup<T>(IReadOnlyDictionary<string, T>? source, StringComparer comparer)
    {
        var d = new Dictionary<string, T>(comparer);
        if (source is not null)
        {
            foreach (var (k, v) in source)
            {
                d[k] = v;
            }
        }

        return d;
    }
}
