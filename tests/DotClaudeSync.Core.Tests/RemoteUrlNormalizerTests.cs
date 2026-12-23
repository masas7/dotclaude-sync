using DotClaudeSync.Core.Remotes;

namespace DotClaudeSync.Core.Tests;

public class RemoteUrlNormalizerTests
{
    [Theory]
    [InlineData("https://github.com/example-org/example-repo")]
    [InlineData("https://github.com/example-org/example-repo.git")]
    [InlineData("https://github.com/Example-Org/Example-Repo.git")]
    [InlineData("https://github.com/example-org/example-repo/")]
    [InlineData("https://github.com/example-org/example-repo.git/")]
    [InlineData("https://github.com/example-org/example-repo.GIT")]
    [InlineData("http://github.com/example-org/example-repo")]
    [InlineData("https://GitHub.com/example-org/example-repo")]
    [InlineData("https://www.github.com/example-org/example-repo")]
    [InlineData("https://github.com:443/example-org/example-repo")]
    [InlineData("https://someone@github.com/example-org/example-repo.git")]
    [InlineData("https://someone:secret@github.com/example-org/example-repo.git")]
    [InlineData("https://x-access-token:ghp_dummy@github.com/example-org/example-repo")]
    [InlineData("git@github.com:example-org/example-repo")]
    [InlineData("git@github.com:example-org/example-repo.git")]
    [InlineData("git@github.com:Example-Org/Example-Repo.git")]
    [InlineData("git@github.com:/example-org/example-repo.git")]
    [InlineData("github.com:example-org/example-repo")]
    [InlineData("ssh://git@github.com/example-org/example-repo/")]
    [InlineData("ssh://git@github.com/example-org/example-repo.git")]
    [InlineData("ssh://git@github.com:22/example-org/example-repo.git")]
    [InlineData("ssh://git@ssh.github.com:443/example-org/example-repo.git")]
    [InlineData("git+ssh://git@github.com/example-org/example-repo")]
    [InlineData("git://github.com/example-org/example-repo.git")]
    [InlineData("  https://github.com/example-org/example-repo  ")]
    [InlineData("https://github.com//example-org//example-repo")]
    [InlineData("https://github.com/example-org/example-repo?foo=bar")]
    public void GitHub_forms_map_to_one_key(string url)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(RemoteKeyKind.Hosted, n.Kind);
        Assert.Equal("github.com/example-org/example-repo", n.Key);
        Assert.Equal("github.com", n.Host);
    }

    [Theory]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git/Widgets")]
    [InlineData("https://contoso@dev.azure.com/contoso/Fabrikam/_git/Widgets")]
    [InlineData("https://user:pat@dev.azure.com/contoso/Fabrikam/_git/Widgets")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git/Widgets/")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git/Widgets.git")]
    [InlineData("https://DEV.AZURE.COM/CONTOSO/FABRIKAM/_git/WIDGETS")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git/_full/Widgets")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git/_optimized/Widgets")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/Fabrikam/Widgets")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/Fabrikam/Widgets.git")]
    [InlineData("ssh://git@ssh.dev.azure.com/v3/contoso/Fabrikam/Widgets")]
    [InlineData("ssh://git@ssh.dev.azure.com:22/v3/contoso/Fabrikam/Widgets")]
    [InlineData("ssh://git@ssh.dev.azure.com:v3/contoso/Fabrikam/Widgets")]
    [InlineData("contoso@vs-ssh.visualstudio.com:v3/contoso/Fabrikam/Widgets")]
    [InlineData("ssh://contoso@vs-ssh.visualstudio.com:22/v3/contoso/Fabrikam/Widgets")]
    [InlineData("https://contoso.visualstudio.com/Fabrikam/_git/Widgets")]
    [InlineData("https://Contoso.VisualStudio.com/Fabrikam/_git/Widgets")]
    [InlineData("https://contoso.visualstudio.com/DefaultCollection/Fabrikam/_git/Widgets")]
    [InlineData("https://contoso.visualstudio.com/defaultcollection/Fabrikam/_git/Widgets")]
    [InlineData("https://user@contoso.visualstudio.com/DefaultCollection/Fabrikam/_git/Widgets")]
    public void Azure_DevOps_forms_map_to_one_key(string url)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(RemoteKeyKind.Hosted, n.Kind);
        Assert.Equal("dev.azure.com/contoso/fabrikam/widgets", n.Key);
        Assert.Equal("dev.azure.com", n.Host);
    }

    [Theory]
    [InlineData("https://dev.azure.com/contoso/My%20Project/_git/My%20Repo")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/My%20Project/My%20Repo")]
    [InlineData("https://contoso.visualstudio.com/DefaultCollection/My%20Project/_git/My%20Repo")]
    [InlineData("https://dev.azure.com/contoso/my%20project/_git/my%20repo")]
    public void Azure_DevOps_names_with_spaces_are_decoded(string url)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal("dev.azure.com/contoso/my project/my repo", n.Key);
    }

    [Theory]
    [InlineData("https://dev.azure.com/contoso/_git/Widgets")]
    [InlineData("https://contoso.visualstudio.com/_git/Widgets")]
    [InlineData("https://contoso.visualstudio.com/DefaultCollection/_git/Widgets")]
    public void Azure_DevOps_without_project_uses_repo_name_as_project(string url)
    {
        Assert.Equal("dev.azure.com/contoso/widgets/widgets", RemoteUrlNormalizer.Normalize(url).Key);
    }

    [Theory]
    [InlineData("https://dev.azure.com/contoso")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/Widgets")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git")]
    [InlineData("https://dev.azure.com/contoso/Fabrikam/_git/Widgets/extra")]
    [InlineData("git@ssh.dev.azure.com:v3/contoso/Fabrikam")]
    [InlineData("git@ssh.dev.azure.com:v2/contoso/Fabrikam/Widgets")]
    [InlineData("https://contoso.visualstudio.com/Fabrikam/Widgets")]
    public void Malformed_Azure_DevOps_paths_are_unparsable(string url)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(RemoteKeyKind.Unparsable, n.Kind);
        Assert.StartsWith("unparsable:", n.Key);
        Assert.NotNull(n.Reason);
    }

    [Theory]
    [InlineData("https://gitlab.example.com/Group/SubGroup/Project.git", "gitlab.example.com/Group/SubGroup/Project")]
    [InlineData("git@gitlab.example.com:Group/SubGroup/Project.git", "gitlab.example.com/Group/SubGroup/Project")]
    [InlineData("ssh://git@GitLab.Example.com:2222/Group/Project.git", "gitlab.example.com/Group/Project")]
    [InlineData("https://bitbucket.org/Team/Repo.git", "bitbucket.org/Team/Repo")]
    [InlineData("https://git.example.com./team/repo", "git.example.com/team/repo")]
    [InlineData("ssh://user@[2001:db8::1]:2222/srv/repo.git", "2001:db8::1/srv/repo")]
    [InlineData("https://tfs.example.com/tfs/Collection/Project/_git/Repo", "tfs.example.com/tfs/Collection/Project/_git/Repo")]
    public void Other_hosts_lowercase_host_and_keep_path_case(string url, string expected)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(RemoteKeyKind.Hosted, n.Kind);
        Assert.Equal(expected, n.Key);
    }

    [Theory]
    [InlineData("/srv/git/repo.git")]
    [InlineData("../other-repo")]
    [InlineData("./repo")]
    [InlineData("~/repos/repo.git")]
    [InlineData(@"C:\repos\repo.git")]
    [InlineData("C:/repos/repo.git")]
    [InlineData(@"\\fileserver\share\repo.git")]
    [InlineData("file:///srv/git/repo.git")]
    [InlineData("file://C:/repos/repo.git")]
    [InlineData("repo.git")]
    public void Local_paths_are_kept_raw(string url)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(RemoteKeyKind.LocalPath, n.Kind);
        Assert.Equal("local:" + url, n.Key);
        Assert.Null(n.Host);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://")]
    [InlineData("https:///example-org/example-repo")]
    [InlineData("https://github.com")]
    [InlineData("https://github.com/")]
    [InlineData("svn://example.com/repo")]
    [InlineData("git@github.com:")]
    [InlineData("ssh://[::1/repo")]
    public void Garbage_is_unparsable(string url)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(RemoteKeyKind.Unparsable, n.Kind);
        Assert.NotNull(n.Reason);
    }

    [Theory]
    [InlineData("https://user:secret@github.com/example-org/example-repo.git", "https://***@github.com/example-org/example-repo.git")]
    [InlineData("https://ghp_dummytoken@github.com/example-org/example-repo", "https://***@github.com/example-org/example-repo")]
    [InlineData("ssh://git:secret@example.com/repo", "ssh://git:***@example.com/repo")]
    [InlineData("ssh://git@example.com/repo", "ssh://git@example.com/repo")]
    [InlineData("git@github.com:example-org/example-repo.git", "git@github.com:example-org/example-repo.git")]
    [InlineData("svn://user:secret@example.com/repo", "svn://user:***@example.com/repo")]
    public void Credentials_are_redacted(string url, string expected)
    {
        var n = RemoteUrlNormalizer.Normalize(url);
        Assert.Equal(expected, n.RedactedUrl);
        Assert.DoesNotContain("secret", n.Key);
        Assert.DoesNotContain("dummytoken", n.Key);
    }

    [Fact]
    public void Different_repositories_get_different_keys()
    {
        var a = RemoteUrlNormalizer.Normalize("https://github.com/example-org/repo-a").Key;
        var b = RemoteUrlNormalizer.Normalize("https://github.com/example-org/repo-b").Key;
        var c = RemoteUrlNormalizer.Normalize("https://github.com/other-org/repo-a").Key;
        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void Repo_named_dot_git_is_not_emptied()
    {
        // ".git" alone is not stripped, otherwise the key would lose its last segment.
        Assert.Equal("github.com/example-org/.git", RemoteUrlNormalizer.Normalize("https://github.com/example-org/.git").Key);
    }

    [Fact]
    public void Github_repo_name_with_dots_is_kept()
    {
        Assert.Equal("github.com/example-org/example.github.io",
            RemoteUrlNormalizer.Normalize("git@github.com:example-org/example.github.io.git").Key);
    }

    [Fact]
    public void Non_ascii_path_is_decoded()
    {
        Assert.Equal("dev.azure.com/contoso/プロジェクト/リポジトリ",
            RemoteUrlNormalizer.Normalize("https://dev.azure.com/contoso/%E3%83%97%E3%83%AD%E3%82%B8%E3%82%A7%E3%82%AF%E3%83%88/_git/%E3%83%AA%E3%83%9D%E3%82%B8%E3%83%88%E3%83%AA").Key);
    }
}
