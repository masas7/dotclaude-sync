namespace DotClaudeSync.Core.Remotes;

/// <summary>What kind of identity a remote URL produced.</summary>
public enum RemoteKeyKind
{
    /// <summary>A hosted repository (network URL). <see cref="NormalizedRemote.Key"/> is the canonical key.</summary>
    Hosted,

    /// <summary>The remote is a local path (or file:// URL). The key is "local:" + the raw value.</summary>
    LocalPath,

    /// <summary>The URL could not be understood. The key is "unparsable:" + the redacted value.</summary>
    Unparsable,
}

/// <summary>Result of normalizing one remote URL.</summary>
/// <param name="RedactedUrl">The input with credentials masked; safe to print or write to a file.</param>
/// <param name="Kind">Kind of key.</param>
/// <param name="Key">Canonical key used to decide "same repository". Always non-null.</param>
/// <param name="Host">Canonical host for <see cref="RemoteKeyKind.Hosted"/>, otherwise null.</param>
/// <param name="Reason">Why the URL is <see cref="RemoteKeyKind.Unparsable"/>, otherwise null.</param>
public sealed record NormalizedRemote(
    string RedactedUrl,
    RemoteKeyKind Kind,
    string Key,
    string? Host,
    string? Reason);

/// <summary>
/// Turns the many spellings of a git remote URL into one canonical key, so that clones of the
/// same repository on different machines (or in different folders) can be matched.
/// </summary>
/// <remarks>
/// Rules:
/// <list type="bullet">
/// <item>https / http / ssh / git / scp-like (<c>user@host:path</c>) forms are all understood.</item>
/// <item>Credentials and ports are dropped; trailing <c>.git</c> and <c>/</c> are removed;
/// path segments are URL-decoded.</item>
/// <item>github.com: <c>github.com/owner/repo</c>, lower-cased (GitHub names are case-insensitive).</item>
/// <item>Azure DevOps (dev.azure.com, ssh.dev.azure.com, vs-ssh.visualstudio.com, *.visualstudio.com):
/// <c>dev.azure.com/org/project/repo</c>, lower-cased.</item>
/// <item>Other hosts: host lower-cased, path case kept.</item>
/// <item>Local paths and file:// URLs: <see cref="RemoteKeyKind.LocalPath"/>, raw value kept.</item>
/// </list>
/// </remarks>
public static class RemoteUrlNormalizer
{
    private static readonly HashSet<string> NetworkSchemes = new(StringComparer.Ordinal)
    {
        "https", "http", "ssh", "git", "git+ssh", "ssh+git", "ftp", "ftps",
    };

    private static readonly HashSet<string> GitHubHosts = new(StringComparer.Ordinal)
    {
        "github.com", "www.github.com", "ssh.github.com",
    };

    public static NormalizedRemote Normalize(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        var s = url.Trim();
        if (s.Length == 0)
        {
            return Unparsable(s, s, "empty URL");
        }

        if (!TrySplit(s, out var parts, out var isLocal, out var failure))
        {
            var redacted = parts?.Redacted ?? s;
            return isLocal ? Local(s) : Unparsable(s, redacted, failure ?? "unrecognized URL");
        }

        var host = parts!.Host.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return Unparsable(s, parts.Redacted, "empty host");
        }

        var segments = SplitPath(parts.Path);
        if (segments.Count > 0)
        {
            var last = segments[^1];
            if (last.Length > 4 && last.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                segments[^1] = last[..^4];
            }
        }

        if (segments.Count == 0)
        {
            return Unparsable(s, parts.Redacted, "no repository path");
        }

        if (GitHubHosts.Contains(host))
        {
            var key = "github.com/" + string.Join('/', segments).ToLowerInvariant();
            return new NormalizedRemote(parts.Redacted, RemoteKeyKind.Hosted, key, "github.com", null);
        }

        if (IsAzureHost(host))
        {
            if (TryAzure(host, parts.User, segments, out var org, out var project, out var repo))
            {
                var key = $"dev.azure.com/{org}/{project}/{repo}".ToLowerInvariant();
                return new NormalizedRemote(parts.Redacted, RemoteKeyKind.Hosted, key, "dev.azure.com", null);
            }

            return Unparsable(s, parts.Redacted, "unrecognized Azure DevOps path");
        }

        var genericKey = host + "/" + string.Join('/', segments);
        return new NormalizedRemote(parts.Redacted, RemoteKeyKind.Hosted, genericKey, host, null);
    }

    // ----------------------------------------------------------------------------------------
    // Splitting

    private sealed record UrlParts(string? Scheme, string? User, string Host, string Path, string Redacted);

    private static bool TrySplit(string s, out UrlParts? parts, out bool isLocal, out string? failure)
    {
        parts = null;
        isLocal = false;
        failure = null;

        var schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0 && IsSchemeName(s.AsSpan(0, schemeEnd)))
        {
            var scheme = s[..schemeEnd].ToLowerInvariant();
            if (scheme == "file")
            {
                isLocal = true;
                return false;
            }

            var rest = s[(schemeEnd + 3)..];
            var slash = rest.IndexOf('/');
            var authority = slash < 0 ? rest : rest[..slash];
            var path = slash < 0 ? string.Empty : rest[slash..];

            string? userInfo = null;
            var at = authority.LastIndexOf('@');
            if (at >= 0)
            {
                userInfo = authority[..at];
                authority = authority[(at + 1)..];
            }

            string host;
            string? port = null;
            if (authority.StartsWith('['))
            {
                var close = authority.IndexOf(']');
                if (close < 0)
                {
                    failure = "unterminated IPv6 host";
                    parts = new UrlParts(scheme, null, string.Empty, path, RedactUrl(scheme, userInfo, authority, path));
                    return false;
                }

                host = authority[1..close];
                var after = authority[(close + 1)..];
                if (after.StartsWith(':'))
                {
                    port = after[1..];
                }
            }
            else
            {
                var colon = authority.IndexOf(':');
                if (colon >= 0)
                {
                    host = authority[..colon];
                    port = authority[(colon + 1)..];
                }
                else
                {
                    host = authority;
                }
            }

            // "ssh://git@host:v3/org/..." is a common mistake mixing scp and URL syntax; git itself
            // rejects it, but treat a non-numeric "port" as the start of the path to be forgiving.
            if (!string.IsNullOrEmpty(port) && !port.All(char.IsAsciiDigit))
            {
                path = "/" + port + path;
            }

            var user = userInfo;
            var colonInUser = user?.IndexOf(':') ?? -1;
            if (colonInUser >= 0)
            {
                user = user![..colonInUser];
            }

            if (!NetworkSchemes.Contains(scheme))
            {
                failure = $"unsupported scheme '{scheme}'";
                parts = new UrlParts(scheme, user, host, path, RedactUrl(scheme, userInfo, authority, path));
                return false;
            }

            // Strip query / fragment (not used by git remotes, but harmless to ignore).
            var q = path.IndexOfAny(['?', '#']);
            if (q >= 0)
            {
                path = path[..q];
            }

            parts = new UrlParts(scheme, user, host, path, RedactUrl(scheme, userInfo, authority, rest[(slash < 0 ? rest.Length : slash)..]));
            return true;
        }

        if (schemeEnd > 0)
        {
            failure = "invalid scheme";
            return false;
        }

        if (LooksLikeLocalPath(s))
        {
            isLocal = true;
            return false;
        }

        // scp-like: [user@]host:path  (no slash before the first colon)
        var firstColon = s.IndexOf(':');
        if (firstColon > 0)
        {
            var before = s[..firstColon];
            if (before.IndexOfAny(['/', '\\']) < 0)
            {
                string? user = null;
                var host = before;
                var at = before.LastIndexOf('@');
                if (at >= 0)
                {
                    user = before[..at];
                    host = before[(at + 1)..];
                }

                if (host.StartsWith('[') && host.EndsWith(']'))
                {
                    host = host[1..^1];
                }

                // scp-like with "[user@host:port]:path" is exotic; not supported.
                var path = s[(firstColon + 1)..];
                parts = new UrlParts(null, user, host, path, s);
                return true;
            }
        }

        // No scheme and no scp-like colon: git treats it as a (relative) local path.
        isLocal = true;
        return false;
    }

    private static bool IsSchemeName(ReadOnlySpan<char> span)
    {
        if (span.Length == 0 || !char.IsAsciiLetter(span[0]))
        {
            return false;
        }

        foreach (var c in span)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool LooksLikeLocalPath(string s)
    {
        if (s[0] is '/' or '\\' or '.' or '~')
        {
            return true;
        }

        // Windows drive: "C:", "C:\x", "C:/x"
        if (s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':' &&
            (s.Length == 2 || s[2] is '\\' or '/'))
        {
            return true;
        }

        return false;
    }

    /// <summary>Masks credentials. For http(s)/ftp any user info is masked (GitHub tokens are often sent
    /// as the user name). For ssh-like schemes only a password part is masked.</summary>
    private static string RedactUrl(string scheme, string? userInfo, string authorityWithoutUser, string pathAndRest)
    {
        if (userInfo is null)
        {
            return $"{scheme}://{authorityWithoutUser}{pathAndRest}";
        }

        string shown;
        if (scheme is "http" or "https" or "ftp" or "ftps")
        {
            shown = "***";
        }
        else
        {
            var colon = userInfo.IndexOf(':');
            shown = colon >= 0 ? userInfo[..colon] + ":***" : userInfo;
        }

        return $"{scheme}://{shown}@{authorityWithoutUser}{pathAndRest}";
    }

    private static List<string> SplitPath(string path)
    {
        var result = new List<string>();
        foreach (var raw in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = Uri.UnescapeDataString(raw).Trim();
            if (seg.Length > 0)
            {
                result.Add(seg);
            }
        }

        return result;
    }

    // ----------------------------------------------------------------------------------------
    // Azure DevOps

    private static bool IsAzureHost(string host) =>
        host == "dev.azure.com" || host == "ssh.dev.azure.com" ||
        host.EndsWith(".visualstudio.com", StringComparison.Ordinal);

    private static bool TryAzure(
        string host, string? user, List<string> segs,
        out string org, out string project, out string repo)
    {
        org = project = repo = string.Empty;

        if (host is "ssh.dev.azure.com" or "vs-ssh.visualstudio.com")
        {
            // v3/{org}/{project}/{repo}
            if (segs.Count == 4 && segs[0].Equals("v3", StringComparison.OrdinalIgnoreCase))
            {
                (org, project, repo) = (segs[1], segs[2], segs[3]);
                return true;
            }

            return false;
        }

        List<string> rest;
        if (host == "dev.azure.com")
        {
            // {org}/{project}/_git/{repo}  or  {org}/_git/{repo}
            if (segs.Count < 3)
            {
                return false;
            }

            org = segs[0];
            rest = segs.GetRange(1, segs.Count - 1);
        }
        else
        {
            // {org}.visualstudio.com/[DefaultCollection/]{project}/_git/{repo}
            org = host[..^".visualstudio.com".Length];
            if (org.Length == 0 || org.Contains('.'))
            {
                return false;
            }

            rest = segs;
            if (rest.Count > 0 && rest[0].Equals("DefaultCollection", StringComparison.OrdinalIgnoreCase))
            {
                rest = rest.GetRange(1, rest.Count - 1);
            }
        }

        var gitIdx = rest.FindIndex(x => x.Equals("_git", StringComparison.OrdinalIgnoreCase));
        if (gitIdx < 0 || gitIdx > 1)
        {
            return false;
        }

        var after = rest.GetRange(gitIdx + 1, rest.Count - gitIdx - 1);

        // Legacy "_git/_full/{repo}" and "_git/_optimized/{repo}" forms.
        if (after.Count == 2 && after[0] is "_full" or "_optimized")
        {
            after.RemoveAt(0);
        }

        if (after.Count != 1)
        {
            return false;
        }

        repo = after[0];

        // When the project has the same name as the repo, the project segment may be omitted.
        project = gitIdx == 1 ? rest[0] : repo;
        return true;
    }

    private static NormalizedRemote Local(string raw) =>
        new(raw, RemoteKeyKind.LocalPath, "local:" + raw, null, null);

    private static NormalizedRemote Unparsable(string raw, string redacted, string reason) =>
        new(redacted, RemoteKeyKind.Unparsable, "unparsable:" + redacted, null, reason);
}
