using DotClaudeSync.Core.Git;

namespace DotClaudeSync.Core.Tests;

public class GitConfigTests
{
    [Fact]
    public void Reads_remotes_in_order()
    {
        var cfg = GitConfig.Parse("""
            [core]
            	repositoryformatversion = 0
            	bare = false
            [remote "origin"]
            	url = https://github.com/example-org/example-repo.git
            	fetch = +refs/heads/*:refs/remotes/origin/*
            [branch "main"]
            	remote = origin
            	merge = refs/heads/main
            [remote "upstream"]
            	url = git@github.com:upstream-org/example-repo.git
            """);

        var remotes = cfg.GetRemotes();
        Assert.Equal(2, remotes.Count);
        Assert.Equal(new GitRemote("origin", "https://github.com/example-org/example-repo.git"), remotes[0]);
        Assert.Equal(new GitRemote("upstream", "git@github.com:upstream-org/example-repo.git"), remotes[1]);
    }

    [Fact]
    public void Section_and_key_names_are_case_insensitive_subsection_is_not()
    {
        var cfg = GitConfig.Parse("""
            [REMOTE "Origin"]
            	URL = https://example.com/a
            [Remote "origin"]
            	Url = https://example.com/b
            """);

        var remotes = cfg.GetRemotes();
        Assert.Equal(2, remotes.Count);
        Assert.Equal("Origin", remotes[0].Name);
        Assert.Equal("origin", remotes[1].Name);
    }

    [Fact]
    public void First_url_of_a_remote_wins()
    {
        var cfg = GitConfig.Parse("""
            [remote "origin"]
            	url = https://example.com/first
            	url = https://example.com/second
            	pushurl = https://example.com/push
            """);
        var r = Assert.Single(cfg.GetRemotes());
        Assert.Equal("https://example.com/first", r.Url);
    }

    [Fact]
    public void Same_remote_split_over_two_sections_is_merged()
    {
        var cfg = GitConfig.Parse("""
            [remote "origin"]
            	fetch = +refs/heads/*:refs/remotes/origin/*
            [core]
            	bare = false
            [remote "origin"]
            	url = https://example.com/repo
            """);
        var r = Assert.Single(cfg.GetRemotes());
        Assert.Equal("https://example.com/repo", r.Url);
    }

    [Fact]
    public void Remote_without_url_is_ignored()
    {
        var cfg = GitConfig.Parse("""
            [remote "origin"]
            	fetch = +refs/heads/*:refs/remotes/origin/*
            """);
        Assert.Empty(cfg.GetRemotes());
    }

    [Fact]
    public void Quotes_escapes_and_comments()
    {
        var cfg = GitConfig.Parse(
            "[remote \"origin\"]\n" +
            "\turl = \"https://example.com/my repo\" ; comment\n" +
            "[remote \"a\\\"b\"]\n" +
            "\turl = https://example.com/x # trailing comment\n" +
            "[remote \"c\"]\n" +
            "\turl = \"https://example.com/has#hash\"\n" +
            "[remote \"d\"]\n" +
            "\turl = https://example.com/back\\\\slash\n");

        var r = cfg.GetRemotes();
        Assert.Equal("https://example.com/my repo", r[0].Url);
        Assert.Equal("a\"b", r[1].Name);
        Assert.Equal("https://example.com/x", r[1].Url);
        Assert.Equal("https://example.com/has#hash", r[2].Url);
        Assert.Equal(@"https://example.com/back\slash", r[3].Url);
    }

    [Fact]
    public void Line_continuation_is_joined()
    {
        var cfg = GitConfig.Parse("[remote \"origin\"]\n\turl = https://example.com/\\\nrepo\n");
        Assert.Equal("https://example.com/repo", Assert.Single(cfg.GetRemotes()).Url);
    }

    [Fact]
    public void Crlf_line_endings_and_bom()
    {
        var cfg = GitConfig.Parse("\uFEFF[remote \"origin\"]\r\n\turl = https://example.com/repo\r\n[core]\r\n\tbare = false\r\n");
        Assert.Equal("https://example.com/repo", Assert.Single(cfg.GetRemotes()).Url);
    }

    [Fact]
    public void Deprecated_dotted_subsection_syntax()
    {
        var cfg = GitConfig.Parse("[remote.Origin]\n\turl = https://example.com/repo\n");
        var r = Assert.Single(cfg.GetRemotes());
        Assert.Equal("origin", r.Name);
    }

    [Fact]
    public void Variable_on_header_line()
    {
        var cfg = GitConfig.Parse("[remote \"origin\"] url = https://example.com/repo\n");
        Assert.Equal("https://example.com/repo", Assert.Single(cfg.GetRemotes()).Url);
    }

    [Fact]
    public void Bare_boolean_key_and_garbage_lines_do_not_break_parsing()
    {
        var cfg = GitConfig.Parse("""
            this is not valid
            [core]
            	bare
            	= nope
            [remote "origin"
            	url = https://example.com/ignored-because-header-broken
            [remote "ok"]
            	url = https://example.com/ok
            """);

        Assert.Contains(cfg.Entries, e => e is { Section: "core", Key: "bare", Value: "true" });
        var r = cfg.GetRemotes();
        Assert.Contains(r, x => x.Name == "ok");
    }

    [Fact]
    public void Empty_text_has_no_remotes()
    {
        Assert.Empty(GitConfig.Parse(string.Empty).GetRemotes());
        Assert.Empty(GitConfig.Parse("# just a comment\n").GetRemotes());
    }

    [Fact]
    public void InsteadOf_longest_prefix_wins()
    {
        var cfg = GitConfig.Parse("""
            [url "https://github.com/"]
            	insteadOf = gh:
            [url "https://github.com/example-org/"]
            	insteadOf = gh:example-org/
            [url "git@github.com:"]
            	pushInsteadOf = https://github.com/
            """);

        var rules = cfg.GetInsteadOfRules();
        Assert.Equal(2, rules.Count);
        Assert.Equal("https://github.com/other/repo", GitConfig.ApplyInsteadOf("gh:other/repo", rules));
        Assert.Equal("https://github.com/example-org/repo", GitConfig.ApplyInsteadOf("gh:example-org/repo", rules));
        Assert.Equal("https://example.com/x", GitConfig.ApplyInsteadOf("https://example.com/x", rules));
    }
}
