namespace DotClaudeSync.Core.SyncTargets;

/// <summary>
/// The folder name Claude Code uses under <c>~/.claude/projects/</c> for a working folder:
/// every UTF-16 code unit that is not an ASCII letter or digit becomes <c>-</c>
/// (<c>D:\x\y</c> → <c>D--x-y</c>, <c>/home/u/x</c> → <c>-home-u-x</c>; non-ASCII letters too).
/// </summary>
public static class MemoryFolderName
{
    /// <summary>
    /// Longer names are cut by Claude Code and get a hash suffix (<c>&lt;first 200&gt;-&lt;hash&gt;</c>).
    /// The hash is not reproduced here; such folders are matched by prefix.
    /// </summary>
    public const int MaxLength = 200;

    public static string FromPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return string.Create(path.Length, path, static (span, p) =>
        {
            for (var i = 0; i < p.Length; i++)
            {
                span[i] = char.IsAsciiLetterOrDigit(p[i]) ? p[i] : '-';
            }
        });
    }

    /// <summary>Whether an existing folder name is the one Claude Code made for <paramref name="path"/>.</summary>
    /// <param name="ignoreCase">True on Windows (paths are case-insensitive, and the case typed by the user is kept).</param>
    public static bool Matches(string folderName, string path, bool ignoreCase)
    {
        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var derived = FromPath(path);
        if (derived.Length <= MaxLength)
        {
            return string.Equals(folderName, derived, cmp);
        }

        return folderName.Length > MaxLength + 1
            && folderName[MaxLength] == '-'
            && folderName.AsSpan(0, MaxLength).Equals(derived.AsSpan(0, MaxLength), cmp);
    }

    /// <summary>The key used to look a folder up: the name itself, or its first <see cref="MaxLength"/> characters for long ones.</summary>
    public static string LookupKey(string name) => name.Length <= MaxLength ? name : name[..MaxLength];
}
