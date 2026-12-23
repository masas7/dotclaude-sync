using System.Text;

namespace DotClaudeSync.Core.Git;

/// <summary>One <c>key = value</c> line of a git config file.</summary>
/// <param name="Section">Section name, lower-cased (e.g. "remote").</param>
/// <param name="Subsection">Subsection (case-sensitive, e.g. "origin"), or null.</param>
/// <param name="Key">Variable name, lower-cased (e.g. "url").</param>
/// <param name="Value">Value after unquoting and unescaping. "true" for a bare key.</param>
public sealed record GitConfigEntry(string Section, string? Subsection, string Key, string Value);

/// <summary>A remote and its (first) fetch URL.</summary>
public sealed record GitRemote(string Name, string Url);

/// <summary>A <c>[url "base"] insteadOf = prefix</c> rule.</summary>
public sealed record InsteadOfRule(string Base, string Prefix);

/// <summary>
/// Minimal, dependency-free reader for git config files (no <c>git</c> process is started).
/// Supports quoting, escapes, comments, line continuation and both subsection syntaxes.
/// <c>include</c> / <c>includeIf</c> are not followed.
/// </summary>
public sealed class GitConfig
{
    private GitConfig(List<GitConfigEntry> entries) => Entries = entries;

    public IReadOnlyList<GitConfigEntry> Entries { get; }

    public static GitConfig Empty { get; } = new([]);

    /// <summary>Reads and parses a file. Returns null if it does not exist.</summary>
    public static GitConfig? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        return Parse(File.ReadAllText(path));
    }

    public static GitConfig Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new GitConfig(new Parser(text).Run());
    }

    /// <summary>Remotes that have a <c>url</c>, in order of appearance. The first <c>url</c> of a remote wins.</summary>
    public IReadOnlyList<GitRemote> GetRemotes()
    {
        var result = new List<GitRemote>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in Entries)
        {
            if (e.Section == "remote" && e.Subsection is { } name && e.Key == "url" && seen.Add(name))
            {
                result.Add(new GitRemote(name, e.Value));
            }
        }

        return result;
    }

    public IReadOnlyList<InsteadOfRule> GetInsteadOfRules()
    {
        var result = new List<InsteadOfRule>();
        foreach (var e in Entries)
        {
            if (e.Section == "url" && e.Subsection is { } b && e.Key == "insteadof" && e.Value.Length > 0)
            {
                result.Add(new InsteadOfRule(b, e.Value));
            }
        }

        return result;
    }

    /// <summary>Applies the longest matching <c>insteadOf</c> prefix, as git does.</summary>
    public static string ApplyInsteadOf(string url, IEnumerable<InsteadOfRule> rules)
    {
        InsteadOfRule? best = null;
        foreach (var r in rules)
        {
            if (url.StartsWith(r.Prefix, StringComparison.Ordinal) &&
                (best is null || r.Prefix.Length > best.Prefix.Length))
            {
                best = r;
            }
        }

        return best is null ? url : best.Base + url[best.Prefix.Length..];
    }

    private sealed class Parser(string text)
    {
        private int _pos;
        private string? _section;
        private string? _subsection;
        private readonly List<GitConfigEntry> _entries = [];

        public List<GitConfigEntry> Run()
        {
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                _pos = 1;
            }

            while (_pos < text.Length)
            {
                SkipBlank();
                if (_pos >= text.Length)
                {
                    break;
                }

                var c = text[_pos];
                if (c is '\n' or '\r')
                {
                    _pos++;
                }
                else if (c is '#' or ';')
                {
                    SkipToEol();
                }
                else if (c == '[')
                {
                    if (!ParseHeader())
                    {
                        SkipToEol();
                    }
                }
                else if (char.IsAsciiLetter(c))
                {
                    ParseVariable();
                }
                else
                {
                    SkipToEol(); // garbage line: ignore
                }
            }

            return _entries;
        }

        private void SkipBlank()
        {
            while (_pos < text.Length && text[_pos] is ' ' or '\t')
            {
                _pos++;
            }
        }

        private void SkipToEol()
        {
            while (_pos < text.Length && text[_pos] != '\n')
            {
                _pos++;
            }
        }

        private bool ParseHeader()
        {
            _pos++; // '['
            var name = new StringBuilder();
            while (_pos < text.Length && (char.IsAsciiLetterOrDigit(text[_pos]) || text[_pos] is '-' or '.'))
            {
                name.Append(text[_pos++]);
            }

            string? sub = null;
            SkipBlank();
            if (_pos < text.Length && text[_pos] == '"')
            {
                _pos++;
                var sb = new StringBuilder();
                while (_pos < text.Length && text[_pos] != '"')
                {
                    if (text[_pos] == '\n')
                    {
                        return false;
                    }

                    if (text[_pos] == '\\' && _pos + 1 < text.Length)
                    {
                        _pos++;
                    }

                    sb.Append(text[_pos++]);
                }

                if (_pos >= text.Length)
                {
                    return false;
                }

                _pos++; // closing quote
                sub = sb.ToString();
                SkipBlank();
            }

            if (_pos >= text.Length || text[_pos] != ']')
            {
                return false;
            }

            _pos++; // ']'

            var full = name.ToString();
            if (sub is null)
            {
                // Deprecated "[section.subsection]" syntax: subsection is lower-cased by git.
                var dot = full.IndexOf('.');
                if (dot >= 0)
                {
                    sub = full[(dot + 1)..].ToLowerInvariant();
                    full = full[..dot];
                }
            }

            if (full.Length == 0)
            {
                return false;
            }

            _section = full.ToLowerInvariant();
            _subsection = sub;
            return true; // a variable may follow on the same line; the main loop handles it
        }

        private void ParseVariable()
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsAsciiLetterOrDigit(text[_pos]) || text[_pos] == '-'))
            {
                _pos++;
            }

            var key = text[start.._pos].ToLowerInvariant();
            SkipBlank();

            string value;
            if (_pos < text.Length && text[_pos] == '=')
            {
                _pos++;
                value = ParseValue();
            }
            else if (_pos >= text.Length || text[_pos] is '\n' or '\r' or '#' or ';')
            {
                value = "true";
                SkipToEol();
            }
            else
            {
                SkipToEol(); // malformed
                return;
            }

            if (_section is not null)
            {
                _entries.Add(new GitConfigEntry(_section, _subsection, key, value));
            }
        }

        private string ParseValue()
        {
            var sb = new StringBuilder();
            var inQuote = false;
            var pendingSpace = 0; // whitespace outside quotes is kept only if followed by more text
            SkipBlank();

            while (_pos < text.Length)
            {
                var c = text[_pos];
                if (c == '\n' || (c == '\r' && Peek(1) == '\n'))
                {
                    break;
                }

                if (!inQuote && c is '#' or ';')
                {
                    SkipToEol();
                    break;
                }

                if (c == '\\')
                {
                    var n = Peek(1);
                    if (n == '\n')
                    {
                        _pos += 2;
                        continue;
                    }

                    if (n == '\r' && Peek(2) == '\n')
                    {
                        _pos += 3;
                        continue;
                    }

                    FlushSpace(sb, ref pendingSpace);
                    sb.Append(n switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        'b' => '\b',
                        '\\' => '\\',
                        '"' => '"',
                        _ => n, // invalid escape: git errors; be lenient
                    });
                    _pos += 2;
                    continue;
                }

                if (c == '"')
                {
                    FlushSpace(sb, ref pendingSpace);
                    inQuote = !inQuote;
                    _pos++;
                    continue;
                }

                if (!inQuote && c is ' ' or '\t' or '\r')
                {
                    pendingSpace++;
                    _pos++;
                    continue;
                }

                FlushSpace(sb, ref pendingSpace);
                sb.Append(c);
                _pos++;
            }

            return sb.ToString();
        }

        private static void FlushSpace(StringBuilder sb, ref int pending)
        {
            if (pending > 0 && sb.Length > 0)
            {
                sb.Append(' ', pending);
            }

            pending = 0;
        }

        private char Peek(int offset) => _pos + offset < text.Length ? text[_pos + offset] : '\0';
    }
}
