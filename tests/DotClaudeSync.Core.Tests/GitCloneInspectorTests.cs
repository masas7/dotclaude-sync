using DotClaudeSync.Core.Git;
using DotClaudeSync.Core.Remotes;

namespace DotClaudeSync.Core.Tests;

public class GitCloneInspectorTests
{
    [Fact]
    public void Normal_clone_reads_origin()
    {
        using var t = new TempTree();
        var work = t.Clone("repo", ("origin", "git@github.com:example-org/example-repo.git"));

        var c = GitCloneInspector.Inspect(work, dotGitIsDirectory: true);

        Assert.Equal(CloneKind.Clone, c.Kind);
        Assert.Null(c.Error);
        Assert.Equal("origin", c.Selected!.Name);
        Assert.Equal("github.com/example-org/example-repo", c.Selected.Normalized.Key);
        Assert.False(c.HasMultipleRemotes);
        Assert.False(c.IsLocalOnly);
    }

    [Fact]
    public void Origin_is_preferred_even_if_not_first()
    {
        using var t = new TempTree();
        var work = t.Clone("repo",
            ("upstream", "https://github.com/upstream-org/example-repo"),
            ("origin", "https://github.com/example-org/example-repo"));

        var c = GitCloneInspector.Inspect(work, true);

        Assert.Equal("origin", c.Selected!.Name);
        Assert.True(c.HasMultipleRemotes);
        Assert.Equal(2, c.Remotes.Count);
    }

    [Fact]
    public void Without_origin_the_first_remote_is_used()
    {
        using var t = new TempTree();
        var work = t.Clone("repo",
            ("upstream", "https://github.com/upstream-org/example-repo"),
            ("fork", "https://github.com/example-org/example-repo"));

        var c = GitCloneInspector.Inspect(work, true);
        Assert.Equal("upstream", c.Selected!.Name);
    }

    [Fact]
    public void No_remote_is_local_only()
    {
        using var t = new TempTree();
        var work = t.Clone("repo");

        var c = GitCloneInspector.Inspect(work, true);

        Assert.True(c.IsLocalOnly);
        Assert.Null(c.Selected);
        Assert.Null(c.Error);
    }

    [Fact]
    public void Missing_config_is_reported_as_error()
    {
        using var t = new TempTree();
        var work = t.Dir("repo");
        t.Dir(Path.Combine("repo", ".git"));

        var c = GitCloneInspector.Inspect(work, true);

        Assert.NotNull(c.Error);
        Assert.False(c.IsLocalOnly);
    }

    [Fact]
    public void Credentials_in_config_are_not_exposed()
    {
        using var t = new TempTree();
        var work = t.Clone("repo", ("origin", "https://user:secret-token@github.com/example-org/example-repo.git"));

        var c = GitCloneInspector.Inspect(work, true);

        Assert.DoesNotContain("secret-token", c.Selected!.Url);
        Assert.DoesNotContain("secret-token", c.Selected.Normalized.RedactedUrl);
        Assert.Equal("github.com/example-org/example-repo", c.Selected.Normalized.Key);
    }

    [Fact]
    public void Worktree_follows_commondir_to_shared_config()
    {
        using var t = new TempTree();
        t.Clone("main", ("origin", "https://dev.azure.com/contoso/Fabrikam/_git/Widgets"));
        t.File(Path.Combine("main", ".git", "worktrees", "feature", "HEAD"), "ref: refs/heads/feature\n");
        t.File(Path.Combine("main", ".git", "worktrees", "feature", "commondir"), "../..\n");
        var wtGitDir = Path.Combine(t.Root, "main", ".git", "worktrees", "feature");
        var wt = t.Dir("feature-wt");
        t.File(Path.Combine("feature-wt", ".git"), $"gitdir: {wtGitDir.Replace('\\', '/')}\n");

        var c = GitCloneInspector.Inspect(wt, dotGitIsDirectory: false);

        Assert.Equal(CloneKind.Worktree, c.Kind);
        Assert.Null(c.Error);
        Assert.Equal(Path.GetFullPath(wtGitDir), c.GitDir);
        Assert.Equal(Path.Combine(t.Root, "main", ".git", "config"), c.ConfigPath);
        Assert.Equal("dev.azure.com/contoso/fabrikam/widgets", c.Selected!.Normalized.Key);
    }

    [Fact]
    public void Worktree_without_commondir_falls_back_two_levels_up()
    {
        using var t = new TempTree();
        t.Clone("main", ("origin", "https://github.com/example-org/example-repo"));
        t.Dir(Path.Combine("main", ".git", "worktrees", "wt1"));
        var wt = t.Dir("wt1");
        t.File(Path.Combine("wt1", ".git"), "gitdir: ../main/.git/worktrees/wt1");

        var c = GitCloneInspector.Inspect(wt, false);

        Assert.Equal(CloneKind.Worktree, c.Kind);
        Assert.Equal("github.com/example-org/example-repo", c.Selected!.Normalized.Key);
    }

    [Fact]
    public void Submodule_reads_its_own_config_via_relative_gitdir()
    {
        using var t = new TempTree();
        t.Clone("super", ("origin", "https://github.com/example-org/super"));
        t.File(Path.Combine("super", ".git", "modules", "libs", "child", "HEAD"), "0000000000000000000000000000000000000000\n");
        t.File(Path.Combine("super", ".git", "modules", "libs", "child", "config"),
            TempTree.Config(("origin", "https://github.com/example-org/child.git")));
        var sub = t.Dir(Path.Combine("super", "libs", "child"));
        t.File(Path.Combine("super", "libs", "child", ".git"), "gitdir: ../../.git/modules/libs/child\n");

        var c = GitCloneInspector.Inspect(sub, false);

        Assert.Equal(CloneKind.Submodule, c.Kind);
        Assert.Equal("github.com/example-org/child", c.Selected!.Normalized.Key);
    }

    [Fact]
    public void Separate_git_dir_is_classified()
    {
        using var t = new TempTree();
        t.File(Path.Combine("store", "repo.git", "config"), TempTree.Config(("origin", "https://github.com/example-org/example-repo")));
        var work = t.Dir("work");
        t.File(Path.Combine("work", ".git"), "gitdir: " + Path.Combine(t.Root, "store", "repo.git"));

        var c = GitCloneInspector.Inspect(work, false);

        Assert.Equal(CloneKind.SeparateGitDir, c.Kind);
        Assert.Equal("github.com/example-org/example-repo", c.Selected!.Normalized.Key);
    }

    [Fact]
    public void Broken_worktree_link_is_reported()
    {
        using var t = new TempTree();
        var wt = t.Dir("orphan");
        t.File(Path.Combine("orphan", ".git"), "gitdir: ../gone/.git/worktrees/orphan\n");

        var c = GitCloneInspector.Inspect(wt, false);

        Assert.Equal(CloneKind.Worktree, c.Kind);
        Assert.NotNull(c.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a gitdir line\n")]
    [InlineData("gitdir:   \n")]
    public void Git_file_without_gitdir_is_an_error(string content)
    {
        using var t = new TempTree();
        var p = t.File(Path.Combine("x", ".git"), content);

        var info = GitCloneInspector.ReadGitFile(p);

        Assert.NotNull(info.Error);
    }

    [Fact]
    public void Worktree_of_a_submodule_is_a_worktree()
    {
        using var t = new TempTree();
        var gd = t.Dir(Path.Combine("super", ".git", "modules", "child", "worktrees", "wt"));
        t.File(Path.Combine("super", ".git", "modules", "child", "worktrees", "wt", "commondir"), "../..");
        t.File(Path.Combine("super", ".git", "modules", "child", "config"),
            TempTree.Config(("origin", "https://github.com/example-org/child")));
        var p = t.File(Path.Combine("wt", ".git"), "gitdir: " + gd);

        var info = GitCloneInspector.ReadGitFile(p);

        Assert.Equal(CloneKind.Worktree, info.Kind);
        Assert.Equal(Path.Combine(t.Root, "super", ".git", "modules", "child"), info.CommonDir);
    }

    [Fact]
    public void InsteadOf_from_repo_config_is_applied()
    {
        using var t = new TempTree();
        var work = t.Clone("repo", ("origin", "gh:example-org/example-repo"));
        File.AppendAllText(Path.Combine(work, ".git", "config"), "[url \"https://github.com/\"]\n\tinsteadOf = gh:\n");

        var c = GitCloneInspector.Inspect(work, true);

        Assert.Equal("github.com/example-org/example-repo", c.Selected!.Normalized.Key);
    }

    [Fact]
    public void Extra_insteadOf_rules_are_applied()
    {
        using var t = new TempTree();
        var work = t.Clone("repo", ("origin", "work:Fabrikam/_git/Widgets"));

        var c = GitCloneInspector.Inspect(work, true, [new InsteadOfRule("https://dev.azure.com/contoso/", "work:")]);

        Assert.Equal("dev.azure.com/contoso/fabrikam/widgets", c.Selected!.Normalized.Key);
    }

    [Fact]
    public void Local_path_remote_is_kept_raw()
    {
        using var t = new TempTree();
        var work = t.Clone("repo", ("origin", "../bare/repo.git"));

        var c = GitCloneInspector.Inspect(work, true);

        Assert.Equal(RemoteKeyKind.LocalPath, c.Selected!.Normalized.Kind);
        Assert.Equal("local:../bare/repo.git", c.Selected.Normalized.Key);
    }
}
