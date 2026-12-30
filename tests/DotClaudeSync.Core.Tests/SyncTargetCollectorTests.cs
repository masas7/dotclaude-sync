using System.Diagnostics;
using System.Text;
using DotClaudeSync.Core.Scanning;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Core.Tests;

public class SyncTargetCollectorTests
{
    private const string RepoUrl = "https://github.com/example-org/example-repo.git";
    private const string RepoKey = "github.com/example-org/example-repo";

    /// <summary>Nothing is tracked by git.</summary>
    private sealed class FakeChecker(Func<string, IReadOnlyList<string>, TrackedCheckResult>? f = null) : ITrackedFileChecker
    {
        public List<string> Asked { get; } = [];

        public TrackedCheckResult Check(string workDir, IReadOnlyList<string> relativePaths)
        {
            Asked.Add(workDir);
            return f?.Invoke(workDir, relativePaths) ?? new TrackedCheckResult(new HashSet<string>(), null);
        }
    }

    private static SyncTargetReport Collect(TempTree t, ITrackedFileChecker? checker = null, long? max = null)
    {
        var scan = new ScanOptions();
        scan.Roots.Add(Path.Combine(t.Root, "src"));
        var clones = Directory.Exists(Path.Combine(t.Root, "src")) ? CloneScanner.Scan(scan).Clones : [];
        return SyncTargetCollector.Collect(
            new SyncTargetOptions
            {
                ClaudeDir = Path.Combine(t.Root, "home", ".claude"),
                TrackedChecker = checker ?? new FakeChecker(),
                MaxFileBytes = max ?? SyncTargetLimits.MaxFileBytes,
            },
            clones);
    }

    private static string Memory(TempTree t, string clonePath, string file, string content) =>
        t.File(Path.Combine("home", ".claude", "projects", MemoryFolderName.FromPath(clonePath), "memory", file), content);

    private static string Claude(string relative) => Path.Combine("home", ".claude", relative);

    [Fact]
    public void User_global_lists_only_the_allow_list()
    {
        using var t = new TempTree();
        t.File(Claude("CLAUDE.md"), "# me\n");
        t.File(Claude("review.md"), "read me\n");
        t.File(Claude("keybindings.json"), "{}");
        t.File(Claude("keybindings.json.bak"), "{}");
        t.File(Claude("settings.json"), "{\"theme\":\"dark\",\"hooks\":{}}");
        t.File(Claude("settings.local.json"), "{\"permissions\":{}}");
        t.File(Claude("history.jsonl"), "{}\n");
        t.File(Claude("stats-cache.json"), "{}");
        t.File(Claude("remote-settings.json"), "{}");
        t.File(Claude(Path.Combine("skills", "mine", "SKILL.md")), "skill\n");
        t.File(Claude(Path.Combine("skills", "mine", "x.lock")), "");
        t.File(Claude(Path.Combine("skills", "synced", "theirs", "SKILL.md")), "synced\n");
        t.File(Claude(Path.Combine("agents", "a.md")), "agent\n");
        t.File(Claude(Path.Combine("commands", "sub", "c.md")), "cmd\n");
        t.File(Claude(Path.Combine("output-styles", "o.md")), "style\n");
        t.File(Claude(Path.Combine("themes", "t.json")), "{}");
        t.File(Claude(Path.Combine("plugins", "marketplaces", "m", "plugin.json")), "{}");
        t.File(Claude(Path.Combine("projects", "p", "abc.jsonl")), "{}\n");
        t.File(Claude(Path.Combine("file-history", "x")), "x");
        t.File(Claude(Path.Combine(".claude", "settings.json")), "{}");

        var r = Collect(t);

        Assert.Equal(
            [
                "CLAUDE.md", "agents/a.md", "commands/sub/c.md", "keybindings.json", "output-styles/o.md",
                "review.md", "settings.json", "skills/mine/SKILL.md", "themes/t.json",
            ],
            r.Files.Select(f => f.RelativePath).Order(StringComparer.Ordinal));
        Assert.All(r.Files, f => Assert.Equal(SyncScope.UserGlobal, f.Scope));
        Assert.True(r.Files.Single(f => f.RelativePath == "review.md").NeedsChoice);
        // A hand-made skill is synced as is (tool-installed ones are told apart by their marker file).
        Assert.False(r.Files.Single(f => f.RelativePath == "skills/mine/SKILL.md").NeedsChoice);
        Assert.False(r.Files.Single(f => f.RelativePath == "CLAUDE.md").NeedsChoice);
    }

    [Fact]
    public void Settings_json_is_hashed_without_hooks_and_statusLine()
    {
        using var t = new TempTree();
        t.File(Claude("settings.json"), "{\r\n  \"theme\": \"dark\",\r\n  \"hooks\": {\"Stop\": []},\r\n  \"statusLine\": {\"command\": \"C:\\\\x.cmd\"}\r\n}\r\n");

        var f = Assert.Single(Collect(t).Files);

        var expected = Encoding.UTF8.GetBytes("{\n  \"theme\": \"dark\"\n}\n");
        Assert.Equal(ContentNormalizer.HashHex(expected), f.ContentHash);
        Assert.Equal(expected.Length, f.NormalizedSize);
        Assert.Equal(["hooks", "statusLine"], f.RemovedKeys);
        Assert.Equal(LineEnding.Crlf, f.LineEnding);
        Assert.True(f.WouldSend);
    }

    [Fact]
    public void Broken_settings_json_is_listed_but_not_sent()
    {
        using var t = new TempTree();
        t.File(Claude("settings.json"), "{\"theme\": ");

        var f = Assert.Single(Collect(t).Files);

        Assert.Equal(SkipReason.InvalidJson, f.Skip);
        Assert.Null(f.ContentHash);
    }

    [Fact]
    public void Credentials_and_claude_json_are_never_opened()
    {
        using var t = new TempTree();
        t.File(Claude("CLAUDE.md"), "# me\n");
        var creds = t.File(Claude(".credentials.json"), "{\"secret\":1}");
        var claudeJson = t.File(Path.Combine("home", ".claude.json"), "{\"oauthAccount\":{}}");
        var inSkill = t.File(Claude(Path.Combine("skills", "s", ".credentials.json")), "{}");
        var inConfigDir = t.File(Claude(".claude.json"), "{}");

        // Hold them open with no sharing: any attempt to read them would fail.
        using var l1 = new FileStream(creds, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var l2 = new FileStream(claudeJson, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var l3 = new FileStream(inSkill, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var l4 = new FileStream(inConfigDir, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var r = Collect(t);

        var f = Assert.Single(r.Files);
        Assert.Equal("CLAUDE.md", f.RelativePath);
        Assert.Equal(0, r.Summary.OtherSkipped);
        Assert.True(ClaudeDirectory.IsNeverRead(creds));
        Assert.True(ClaudeDirectory.IsNeverRead(claudeJson));
    }

    [Fact]
    public void Memory_and_local_files_are_linked_by_canonical_url()
    {
        using var t = new TempTree();
        var clone = t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        Memory(t, clone, "MEMORY.md", "- fact\n");
        Memory(t, clone, Path.Combine("deep", "x.md"), "x\n");
        t.File(Path.Combine("src", "repo", "CLAUDE.local.md"), "local\n");
        t.File(Path.Combine("src", "repo", "pkg", "CLAUDE.local.md"), "pkg\n");
        t.File(Path.Combine("src", "repo", "node_modules", "m", "CLAUDE.local.md"), "skipped\n");

        var r = Collect(t);

        var repo = Assert.Single(r.Repositories);
        Assert.Equal(RepoKey, repo.CanonicalUrl);
        Assert.Equal(MemoryFolderName.FromPath(clone), repo.Clones[0].MemoryFolderFound);
        Assert.Equal(["MEMORY.md", "deep/x.md"],
            r.Files.Where(f => f.Scope == SyncScope.ProjectMemory).Select(f => f.RelativePath));
        Assert.Equal(["CLAUDE.local.md", "pkg/CLAUDE.local.md"],
            r.Files.Where(f => f.Scope == SyncScope.ProjectLocal).Select(f => f.RelativePath));
        Assert.All(r.Files, f => Assert.Equal(RepoKey, f.CanonicalUrl));
        Assert.All(r.Files, f => Assert.Equal(clone, f.ClonePath));
        Assert.Empty(r.Unlinked);
    }

    [Fact]
    public void Worktree_memory_is_not_sent_but_its_local_file_is_and_submodules_are_ignored()
    {
        using var t = new TempTree();
        var clone = t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        t.File(Path.Combine("src", "repo", "CLAUDE.local.md"), "main\n");

        // worktree of src/repo
        var wtGit = t.Dir(Path.Combine("src", "repo", ".git", "worktrees", "wt"));
        t.File(Path.Combine("src", "repo", ".git", "worktrees", "wt", "commondir"), "../..");
        var wt = t.Dir(Path.Combine("src", "repo-wt"));
        t.File(Path.Combine("src", "repo-wt", ".git"), "gitdir: " + wtGit);
        t.File(Path.Combine("src", "repo-wt", "CLAUDE.local.md"), "worktree\n");

        // submodule inside src/repo
        t.File(Path.Combine("src", "repo", ".git", "modules", "sub", "config"),
            TempTree.Config(("origin", "https://github.com/example-org/sub")));
        var sub = t.Dir(Path.Combine("src", "repo", "sub"));
        t.File(Path.Combine("src", "repo", "sub", ".git"), "gitdir: ../.git/modules/sub");
        t.File(Path.Combine("src", "repo", "sub", "CLAUDE.local.md"), "submodule\n");

        Memory(t, clone, "MEMORY.md", "main\n");
        Memory(t, wt, "MEMORY.md", "worktree\n");
        Memory(t, sub, "MEMORY.md", "submodule\n");

        var checker = new FakeChecker();
        var r = Collect(t, checker);

        var repo = Assert.Single(r.Repositories);
        Assert.Equal(2, repo.Clones.Count);
        Assert.Null(repo.Clones.Single(c => c.WorkingFolder.Path == wt).MemoryFolderFound);

        var mem = Assert.Single(r.Files, f => f.Scope == SyncScope.ProjectMemory);
        Assert.Equal(clone, mem.ClonePath);

        var local = r.Files.Where(f => f.Scope == SyncScope.ProjectLocal).ToList();
        Assert.Equal(2, local.Count);
        Assert.Contains(local, f => f.ClonePath == clone && f.RelativePath == "CLAUDE.local.md");
        Assert.Contains(local, f => f.ClonePath == wt && f.RelativePath == "CLAUDE.local.md");
        Assert.DoesNotContain(r.Files, f => f.FullPath.StartsWith(sub, StringComparison.Ordinal));
        Assert.DoesNotContain(sub, checker.Asked);

        Assert.Equal(2, r.Unlinked.Count);
        Assert.Contains(r.Unlinked, u => u.Reason == UnlinkedReason.Worktree && u.ClonePath == wt);
        Assert.Contains(r.Unlinked, u => u.Reason == UnlinkedReason.Submodule && u.ClonePath == sub);

        // The two CLAUDE.local.md differ: one divergent path.
        var d = Assert.Single(r.Divergent);
        Assert.Equal(SyncScope.ProjectLocal, d.Scope);
    }

    [Fact]
    public void Divergence_is_counted_per_path_of_a_repository_after_normalizing()
    {
        using var t = new TempTree();
        var a = t.Clone(Path.Combine("src", "a"), ("origin", RepoUrl));
        var b = t.Clone(Path.Combine("src", "b"), ("origin", "git@github.com:Example-Org/Example-Repo"));
        var c = t.Clone(Path.Combine("src", "c"), ("origin", RepoUrl));
        var other = t.Clone(Path.Combine("src", "other"), ("origin", "https://github.com/example-org/other"));

        // same content, different line endings / BOM -> not divergent
        Memory(t, a, "MEMORY.md", "- one\n- two\n");
        Memory(t, b, "MEMORY.md", "\uFEFF- one\r\n- two\r\n");

        // three copies, two contents -> one divergent path
        Memory(t, a, "x.md", "x\n");
        Memory(t, b, "x.md", "x\n");
        Memory(t, c, "x.md", "changed\n");

        // only in one clone -> not divergent
        Memory(t, a, "only-a.md", "a\n");

        // same relative path in another repository -> not compared
        Memory(t, other, "only-a.md", "other\n");

        // CLAUDE.local.md differs -> divergent
        t.File(Path.Combine("src", "a", "CLAUDE.local.md"), "a\n");
        t.File(Path.Combine("src", "b", "CLAUDE.local.md"), "b\n");

        // too large: listed, not compared
        Memory(t, a, "big.md", new string('x', 100));
        Memory(t, b, "big.md", new string('y', 100));

        var r = Collect(t, max: 50);

        Assert.Equal(2, r.Repositories.Count);
        Assert.Equal(3, r.Repositories.Single(x => x.CanonicalUrl == RepoKey).Clones.Count);
        Assert.Equal(2, r.Summary.DivergentPaths);
        Assert.Contains(r.Divergent, d => d.Scope == SyncScope.ProjectMemory && d.RelativePath == "x.md" && d.DistinctContents == 2 && d.Files.Count == 3);
        Assert.Contains(r.Divergent, d => d.Scope == SyncScope.ProjectLocal && d.RelativePath == "CLAUDE.local.md");
        Assert.Equal(2, r.Summary.TooLarge);
        Assert.All(r.Files.Where(f => f.RelativePath == "big.md"), f => Assert.Null(f.ContentHash));
    }

    [Fact]
    public void Memory_without_a_hosted_remote_is_unlinked()
    {
        using var t = new TempTree();
        var local = t.Clone(Path.Combine("src", "local-only"));
        var path = t.Clone(Path.Combine("src", "path-remote"), ("origin", "/srv/git/repo.git"));
        Memory(t, local, "MEMORY.md", "a\n");
        Memory(t, path, "MEMORY.md", "b\n");
        t.File(Path.Combine("home", ".claude", "projects", "-gone-folder", "memory", "MEMORY.md"), "c\n");
        t.File(Path.Combine("home", ".claude", "projects", "-no-memory", "abc.jsonl"), "{}\n");
        t.File(Path.Combine("home", ".claude", "projects", MemoryFolderName.FromPath(Path.Combine(path, "sub")), "memory", "MEMORY.md"), "d\n");
        t.File(Path.Combine("src", "local-only", "CLAUDE.local.md"), "x\n");

        var r = Collect(t);

        Assert.Empty(r.Repositories);
        Assert.Empty(r.Files);
        Assert.Equal(5, r.Unlinked.Count);
        Assert.Contains(r.Unlinked, u => u.Reason == UnlinkedReason.InsideClone && u.ClonePath == path);
        Assert.Contains(r.Unlinked, u => u.Scope == SyncScope.ProjectMemory && u.Reason == UnlinkedReason.NoRemote && u.ClonePath == local);
        Assert.Contains(r.Unlinked, u => u.Reason == UnlinkedReason.LocalPathRemote && u.ClonePath == path);
        Assert.Contains(r.Unlinked, u => u.Reason == UnlinkedReason.NoCloneFound && u.MemoryFolderName == "-gone-folder");
        Assert.Contains(r.Unlinked, u => u.Scope == SyncScope.ProjectLocal && u.Reason == UnlinkedReason.NoRemote);
        Assert.Equal(5, r.Summary.UnlinkedFiles);
        Assert.Equal(0, r.Summary.FilesToSend);
    }

    [Fact]
    public void Local_files_tracked_by_git_or_unknown_are_not_sent()
    {
        using var t = new TempTree();
        var a = t.Clone(Path.Combine("src", "a"), ("origin", RepoUrl));
        t.Clone(Path.Combine("src", "b"), ("origin", "https://github.com/example-org/b"));
        t.File(Path.Combine("src", "a", "CLAUDE.local.md"), "tracked\n");
        t.File(Path.Combine("src", "a", "x", "CLAUDE.local.md"), "untracked\n");
        t.File(Path.Combine("src", "b", "CLAUDE.local.md"), "unknown\n");

        var checker = new FakeChecker((dir, paths) => dir == a
            ? new TrackedCheckResult(new HashSet<string> { "CLAUDE.local.md" }, null)
            : new TrackedCheckResult(null, "git not found"));
        var r = Collect(t, checker);

        Assert.Equal(SkipReason.TrackedByGit, r.Files.Single(f => f.ClonePath == a && f.RelativePath == "CLAUDE.local.md").Skip);
        Assert.True(r.Files.Single(f => f.RelativePath == "x/CLAUDE.local.md").WouldSend);
        var unknown = r.Files.Single(f => f.CanonicalUrl == "github.com/example-org/b");
        Assert.Equal(SkipReason.TrackingUnknown, unknown.Skip);
        Assert.Equal("git not found", unknown.SkipDetail);
    }

    [GitFact]
    public void Real_git_tells_tracked_from_untracked()
    {
        using var t = new TempTree();
        var work = t.Dir("w");
        Assert.True(Git(work, "init", "-q"));

        t.File(Path.Combine("w", "sub", "CLAUDE.local.md"), "tracked\n");
        t.File(Path.Combine("w", "CLAUDE.local.md"), "untracked\n");
        Assert.True(Git(work, "add", "sub/CLAUDE.local.md"));

        var result = new GitTrackedFileChecker().Check(work, ["CLAUDE.local.md", "sub/CLAUDE.local.md"]);

        Assert.Null(result.Error);
        Assert.Equal(["sub/CLAUDE.local.md"], result.Tracked!);
    }

    [Fact]
    public void Binary_files_are_marked_not_text()
    {
        using var t = new TempTree();
        var p = Path.Combine(t.Root, "home", ".claude", "themes", "img.png");
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);

        var f = Assert.Single(Collect(t).Files);

        Assert.Equal(SkipReason.NotText, f.Skip);
        Assert.False(f.IsText);
        Assert.NotNull(f.ContentHash);
    }

    [Fact]
    public void Nested_and_tool_made_clones_are_marked()
    {
        using var t = new TempTree();
        t.Clone(Path.Combine("src", "outer"), ("origin", "https://github.com/example-org/outer"));
        var nested = t.Clone(Path.Combine("src", "outer", "vendor", "inner"), ("origin", "https://github.com/example-org/inner"));
        var hidden = t.Clone(Path.Combine("src", ".tool", "cache", "x"), ("origin", "https://github.com/example-org/x"));
        var cloud = t.Clone(Path.Combine("src", "OneDrive.Example", "y"), ("origin", "https://github.com/example-org/y"));

        var r = Collect(t);

        RepositoryClone Of(string p) => r.Repositories.SelectMany(x => x.Clones).Single(c => c.WorkingFolder.Path == p);
        Assert.Equal(CloneMarks.Nested, Of(nested).Marks);
        Assert.Equal(CloneMarks.UnderHiddenFolder, Of(hidden).Marks);
        Assert.Equal(CloneMarks.UnderCloudSyncFolder, Of(cloud).Marks);
        Assert.Equal(CloneMarks.None, r.Repositories.Single(x => x.CanonicalUrl.EndsWith("/outer", StringComparison.Ordinal)).Clones[0].Marks);
        Assert.Equal(3, r.Summary.MarkedClones);
    }

    [Fact]
    public void Collecting_writes_nothing()
    {
        using var t = new TempTree();
        var clone = t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        t.File(Claude("CLAUDE.md"), "# me\n");
        t.File(Claude("settings.json"), "{\"hooks\":{}}");
        Memory(t, clone, "MEMORY.md", "m\r\n");
        t.File(Path.Combine("src", "repo", "CLAUDE.local.md"), "l\n");
        var before = Snapshot(t.Root);

        Collect(t);

        Assert.Equal(before, Snapshot(t.Root));
    }

    private static List<string> Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => $"{p}|{(File.Exists(p) ? new FileInfo(p).Length : -1)}|{File.GetLastWriteTimeUtc(p):O}")
            .Order(StringComparer.Ordinal)
            .ToList();

    internal static bool Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(dir);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        try
        {
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

/// <summary>Runs only when git is installed.</summary>
public sealed class GitFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Available = new(() => SyncTargetCollectorTests.Git(Path.GetTempPath(), "--version"));

    public GitFactAttribute()
    {
        if (!Available.Value)
        {
            Skip = "git is not installed";
        }
    }
}
