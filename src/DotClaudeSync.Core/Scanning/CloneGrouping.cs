using DotClaudeSync.Core.Git;
using DotClaudeSync.Core.Remotes;

namespace DotClaudeSync.Core.Scanning;

/// <summary>Clones that share one canonical key (= the same repository).</summary>
public sealed record CloneGroup(string Key, RemoteKeyKind KeyKind, IReadOnlyList<CloneInfo> Clones);

/// <summary>Summary counts for a scan.</summary>
public sealed record ScanSummary(
    int WorkingFolders,
    int Clones,
    int Worktrees,
    int Submodules,
    int SeparateGitDirs,
    int LocalOnly,
    int MultipleRemotes,
    int LocalPathRemotes,
    int UnparsableUrls,
    int Broken,
    int Keys,
    int KeysWithMoreThanOneClone);

public static class CloneGrouping
{
    /// <summary>
    /// Groups clones by the canonical key of their selected remote. Clones without a remote
    /// (or that could not be read) are not grouped. Ordered by size (desc), then key.
    /// </summary>
    public static IReadOnlyList<CloneGroup> Group(IEnumerable<CloneInfo> clones) =>
        clones
            .Where(c => c.Selected is not null)
            .GroupBy(c => c.Selected!.Normalized.Key, StringComparer.Ordinal)
            .Select(g => new CloneGroup(g.Key, g.First().Selected!.Normalized.Kind, g.ToList()))
            .OrderByDescending(g => g.Clones.Count)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

    public static ScanSummary Summarize(IReadOnlyList<CloneInfo> clones)
    {
        var groups = Group(clones);
        return new ScanSummary(
            WorkingFolders: clones.Count,
            Clones: clones.Count(c => c.Kind == CloneKind.Clone),
            Worktrees: clones.Count(c => c.Kind == CloneKind.Worktree),
            Submodules: clones.Count(c => c.Kind == CloneKind.Submodule),
            SeparateGitDirs: clones.Count(c => c.Kind == CloneKind.SeparateGitDir),
            LocalOnly: clones.Count(c => c.IsLocalOnly),
            MultipleRemotes: clones.Count(c => c.HasMultipleRemotes),
            LocalPathRemotes: clones.Count(c => c.Selected?.Normalized.Kind == RemoteKeyKind.LocalPath),
            UnparsableUrls: clones.Sum(c => c.Remotes.Count(r => r.Normalized.Kind == RemoteKeyKind.Unparsable)),
            Broken: clones.Count(c => c.Error is not null),
            Keys: groups.Count(g => g.KeyKind == RemoteKeyKind.Hosted),
            KeysWithMoreThanOneClone: groups.Count(g => g.KeyKind == RemoteKeyKind.Hosted && g.Clones.Count > 1));
    }
}
