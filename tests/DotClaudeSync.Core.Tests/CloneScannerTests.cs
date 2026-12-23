using DotClaudeSync.Core.Git;
using DotClaudeSync.Core.Scanning;

namespace DotClaudeSync.Core.Tests;

public class CloneScannerTests
{
    private static ScanResult ScanOnly(params string[] roots)
    {
        var o = new ScanOptions();
        o.Roots.AddRange(roots);
        return CloneScanner.Scan(o);
    }

    [Fact]
    public void Finds_clones_nested_clones_worktrees_and_submodules_and_groups_them()
    {
        using var t = new TempTree();
        t.Clone(Path.Combine("a", "example-repo"), ("origin", "https://github.com/example-org/example-repo.git"));
        t.Clone(Path.Combine("b", "deep", "example-repo-copy"), ("origin", "git@github.com:Example-Org/Example-Repo"));
        t.Clone(Path.Combine("a", "example-repo", "vendor", "nested"), ("origin", "https://github.com/example-org/nested"));
        t.Clone(Path.Combine("c", "scratch"));

        // worktree of a/example-repo
        var wtGit = t.Dir(Path.Combine("a", "example-repo", ".git", "worktrees", "wt"));
        t.File(Path.Combine("a", "example-repo", ".git", "worktrees", "wt", "commondir"), "../..");
        t.Dir("example-repo-wt");
        t.File(Path.Combine("example-repo-wt", ".git"), "gitdir: " + wtGit);

        // submodule inside a/example-repo
        t.File(Path.Combine("a", "example-repo", ".git", "modules", "sub", "config"),
            TempTree.Config(("origin", "https://github.com/example-org/sub")));
        t.Dir(Path.Combine("a", "example-repo", "sub"));
        t.File(Path.Combine("a", "example-repo", "sub", ".git"), "gitdir: ../.git/modules/sub");

        var r = ScanOnly(t.Root);

        Assert.Empty(r.MissingRoots);
        Assert.Equal(6, r.Clones.Count);

        var groups = CloneGrouping.Group(r.Clones);
        var main = groups.Single(g => g.Key == "github.com/example-org/example-repo");
        Assert.Equal(3, main.Clones.Count);
        Assert.Contains(main.Clones, c => c.Kind == CloneKind.Worktree);

        var s = CloneGrouping.Summarize(r.Clones);
        Assert.Equal(4, s.Clones);
        Assert.Equal(1, s.Worktrees);
        Assert.Equal(1, s.Submodules);
        Assert.Equal(1, s.LocalOnly);
        Assert.Equal(3, s.Keys);
        Assert.Equal(1, s.KeysWithMoreThanOneClone);
    }

    [Fact]
    public void Skips_node_modules_bin_obj_and_does_not_enter_dot_git()
    {
        using var t = new TempTree();
        t.Clone(Path.Combine("node_modules", "pkg"), ("origin", "https://github.com/example-org/pkg"));
        t.Clone(Path.Combine("proj", "bin", "x"), ("origin", "https://github.com/example-org/x"));
        t.Clone(Path.Combine("proj", "obj", "y"), ("origin", "https://github.com/example-org/y"));
        var proj = t.Clone("proj", ("origin", "https://github.com/example-org/proj"));

        // something clone-like inside .git must not be reported
        t.Clone(Path.Combine("proj", ".git", "inner"), ("origin", "https://github.com/example-org/inner"));

        var r = ScanOnly(t.Root);

        var c = Assert.Single(r.Clones);
        Assert.Equal(proj, c.Path);
        Assert.True(r.Stats.SkippedByName >= 3);
    }

    [Fact]
    public void Extra_skip_names_are_honoured()
    {
        using var t = new TempTree();
        t.Clone(Path.Combine("archive", "old"), ("origin", "https://github.com/example-org/old"));
        var o = new ScanOptions();
        o.Roots.Add(t.Root);
        o.SkipNames.Add("Archive");

        Assert.Empty(CloneScanner.Scan(o).Clones);
    }

    [Fact]
    public void Root_that_is_itself_a_clone_is_found()
    {
        using var t = new TempTree();
        var work = t.Clone("only", ("origin", "https://github.com/example-org/only"));

        var r = ScanOnly(work);

        Assert.Equal(work, Assert.Single(r.Clones).Path);
    }

    [Fact]
    public void Missing_root_is_reported_not_thrown()
    {
        using var t = new TempTree();
        var missing = Path.Combine(t.Root, "does-not-exist");

        var r = ScanOnly(missing, t.Root);

        Assert.Equal([missing], r.MissingRoots);
        Assert.Empty(r.Clones);
    }

    [Fact]
    public void Same_folder_given_twice_is_reported_once()
    {
        using var t = new TempTree();
        t.Clone("repo", ("origin", "https://github.com/example-org/repo"));

        var r = ScanOnly(t.Root, t.Root + Path.DirectorySeparatorChar);

        Assert.Single(r.Clones);
    }

    [Fact]
    public void Symlinked_folders_are_not_followed()
    {
        using var t = new TempTree();
        t.Clone(Path.Combine("real", "repo"), ("origin", "https://github.com/example-org/repo"));
        var scanRoot = t.Dir("scan");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(scanRoot, "link"), Path.Combine(t.Root, "real"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // creating symlinks needs a privilege on some Windows machines; nothing to test then
        }

        var r = ScanOnly(scanRoot);

        Assert.Empty(r.Clones);
        Assert.Equal(1, r.Stats.ReparsePointsSkipped);
    }

    [Fact]
    public void Junctions_are_not_followed_on_windows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var t = new TempTree();
        t.Clone(Path.Combine("real", "repo"), ("origin", "https://github.com/example-org/repo"));
        var scanRoot = t.Dir("scan");
        var link = Path.Combine(scanRoot, "junction");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                   "cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(t.Root, "real")}\"")
               { RedirectStandardOutput = true, UseShellExecute = false })!)
        {
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        var r = ScanOnly(scanRoot);

        Assert.Empty(r.Clones);
        Assert.Equal(1, r.Stats.ReparsePointsSkipped);
    }

    [Fact]
    public void Cancellation_stops_the_scan()
    {
        using var t = new TempTree();
        t.Clone("repo", ("origin", "https://github.com/example-org/repo"));
        var o = new ScanOptions();
        o.Roots.Add(t.Root);

        var r = CloneScanner.Scan(o, new CancellationToken(canceled: true));

        Assert.True(r.Cancelled);
        Assert.Empty(r.Clones);
    }

    [Fact]
    public void Default_roots_are_not_empty()
    {
        Assert.NotEmpty(CloneScanner.DefaultRoots());
    }
}
