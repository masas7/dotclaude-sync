namespace DotClaudeSync.Core.Tests;

/// <summary>A throw-away folder tree for file-system tests.</summary>
internal sealed class TempTree : IDisposable
{
    public TempTree()
    {
        Root = Path.Combine(Path.GetTempPath(), "dcs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Dir(string relative)
    {
        var p = Path.Combine(Root, relative);
        Directory.CreateDirectory(p);
        return p;
    }

    public string File(string relative, string content)
    {
        var p = Path.Combine(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, content);
        return p;
    }

    /// <summary>Creates a normal clone layout (<c>.git</c> directory) and returns the working folder.</summary>
    public string Clone(string relative, params (string Name, string Url)[] remotes)
    {
        var work = Dir(relative);
        File(Path.Combine(relative, ".git", "HEAD"), "ref: refs/heads/main\n");
        File(Path.Combine(relative, ".git", "config"), Config(remotes));
        return work;
    }

    public static string Config(params (string Name, string Url)[] remotes)
    {
        var text = "[core]\n\trepositoryformatversion = 0\n";
        foreach (var (name, url) in remotes)
        {
            text += $"[remote \"{name}\"]\n\turl = {url}\n\tfetch = +refs/heads/*:refs/remotes/{name}/*\n";
        }

        return text;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
