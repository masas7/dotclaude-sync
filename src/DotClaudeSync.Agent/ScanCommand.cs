using System.Text.Json;
using System.Text.Json.Serialization;
using DotClaudeSync.Core.Git;
using DotClaudeSync.Core.Remotes;
using DotClaudeSync.Core.Scanning;

namespace DotClaudeSync.Agent;

internal static class ScanCommand
{
    public static int Run(string[] args)
    {
        var options = new ScanOptions();
        string? jsonPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            string Next()
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"{args[i]} needs a value");
                }

                return args[++i];
            }

            try
            {
                switch (args[i])
                {
                    case "--root":
                        options.Roots.Add(Next());
                        break;
                    case "--skip":
                        options.SkipNames.Add(Next());
                        break;
                    case "--json":
                        jsonPath = Next();
                        break;
                    default:
                        Console.Error.WriteLine($"Unknown option: {args[i]}");
                        return 1;
                }
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        options.GlobalInsteadOf.AddRange(CloneScanner.LoadGlobalInsteadOf());

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var roots = options.Roots.Count > 0 ? options.Roots : CloneScanner.DefaultRoots().ToList();
        Console.Error.WriteLine($"Scanning {string.Join(", ", roots)} ... (Ctrl+C to stop)");

        var result = CloneScanner.Scan(options, cts.Token);
        var groups = CloneGrouping.Group(result.Clones);
        var summary = CloneGrouping.Summarize(result.Clones);

        TextReport.Write(Console.Out, result, groups, summary);

        if (jsonPath is not null)
        {
            var doc = JsonReport.Build(result, groups, summary);
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(doc, JsonReport.Options));
            Console.WriteLine($"JSON written to {Path.GetFullPath(jsonPath)}");
        }

        if (result.Cancelled)
        {
            return 130;
        }

        // Every root missing is almost certainly a typo: make it visible to scripts.
        return result.MissingRoots.Count == result.Roots.Count ? 2 : 0;
    }
}

internal static class TextReport
{
    public static void Write(TextWriter w, ScanResult result, IReadOnlyList<CloneGroup> groups, ScanSummary s)
    {
        var hosted = groups.Where(g => g.KeyKind == RemoteKeyKind.Hosted).ToList();
        w.WriteLine();
        w.WriteLine($"== Repositories by remote ({hosted.Count} keys) ==");
        foreach (var g in hosted)
        {
            WriteGroup(w, g);
        }

        var local = groups.Where(g => g.KeyKind == RemoteKeyKind.LocalPath).ToList();
        if (local.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== Remote is a local path ({local.Count}) ==");
            foreach (var g in local)
            {
                WriteGroup(w, g);
            }
        }

        var unparsable = result.Clones
            .SelectMany(c => c.Remotes.Where(r => r.Normalized.Kind == RemoteKeyKind.Unparsable).Select(r => (c, r)))
            .ToList();
        if (unparsable.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== Unparsable remote URLs ({unparsable.Count}) ==");
            foreach (var (c, r) in unparsable)
            {
                w.WriteLine($"  {r.Url}  [{r.Name}] ({r.Normalized.Reason})");
                w.WriteLine($"      {c.Path}");
            }
        }

        var localOnly = result.Clones.Where(c => c.IsLocalOnly).ToList();
        if (localOnly.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== No remote (local only) ({localOnly.Count}) ==");
            foreach (var c in localOnly)
            {
                w.WriteLine($"  {KindLabel(c.Kind),-10} {c.Path}");
            }
        }

        var broken = result.Clones.Where(c => c.Error is not null).ToList();
        if (broken.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== Could not read ({broken.Count}) ==");
            foreach (var c in broken)
            {
                w.WriteLine($"  {KindLabel(c.Kind),-10} {c.Path}  ({c.Error})");
            }
        }

        if (result.MissingRoots.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("== Roots not found ==");
            foreach (var r in result.MissingRoots)
            {
                w.WriteLine($"  {r}");
            }
        }

        var st = result.Stats;
        w.WriteLine();
        w.WriteLine("== Summary ==");
        w.WriteLine($"  working folders     {s.WorkingFolders}");
        w.WriteLine($"    clones            {s.Clones}");
        w.WriteLine($"    worktrees         {s.Worktrees}");
        w.WriteLine($"    submodules        {s.Submodules}");
        w.WriteLine($"    separate gitdir   {s.SeparateGitDirs}");
        w.WriteLine($"  repository keys     {s.Keys} ({s.KeysWithMoreThanOneClone} with more than one working folder)");
        w.WriteLine($"  local only          {s.LocalOnly}");
        w.WriteLine($"  multiple remotes    {s.MultipleRemotes}");
        w.WriteLine($"  local-path remotes  {s.LocalPathRemotes}");
        w.WriteLine($"  unparsable URLs     {s.UnparsableUrls}");
        w.WriteLine($"  could not read      {s.Broken}");
        w.WriteLine($"  folders visited     {st.DirectoriesVisited}");
        w.WriteLine($"  access denied       {st.AccessDenied}");
        w.WriteLine($"  other errors        {st.OtherErrors}");
        w.WriteLine($"  links not followed  {st.ReparsePointsSkipped}");
        w.WriteLine($"  skipped by name     {st.SkippedByName}");
        w.WriteLine($"  missing roots       {result.MissingRoots.Count}");
        w.WriteLine($"  elapsed             {result.Elapsed.TotalSeconds:F1} s{(result.Cancelled ? " (cancelled)" : string.Empty)}");
    }

    private static void WriteGroup(TextWriter w, CloneGroup g)
    {
        var kinds = string.Join(", ", g.Clones
            .GroupBy(c => c.Kind)
            .OrderBy(k => k.Key)
            .Select(k => $"{KindLabel(k.Key)} x{k.Count()}"));
        w.WriteLine($"{g.Key}  ({g.Clones.Count}: {kinds})");
        foreach (var c in g.Clones)
        {
            var notes = new List<string>();
            if (c.Selected is { Name: not "origin" } sel)
            {
                notes.Add($"remote '{sel.Name}'");
            }

            if (c.HasMultipleRemotes)
            {
                notes.Add($"{c.Remotes.Count} remotes: {string.Join(", ", c.Remotes.Select(r => r.Name))}");
            }

            var suffix = notes.Count > 0 ? $"  [{string.Join("; ", notes)}]" : string.Empty;
            w.WriteLine($"    {KindLabel(c.Kind),-10} {c.Path}{suffix}");
        }
    }

    private static string KindLabel(CloneKind k) => k switch
    {
        CloneKind.Clone => "clone",
        CloneKind.Worktree => "worktree",
        CloneKind.Submodule => "submodule",
        CloneKind.SeparateGitDir => "sep-gitdir",
        _ => k.ToString(),
    };
}

internal static class JsonReport
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static object Build(ScanResult result, IReadOnlyList<CloneGroup> groups, ScanSummary summary) => new
    {
        schemaVersion = 1,
        machine = Environment.MachineName,
        os = Environment.OSVersion.Platform.ToString(),
        scannedAtUtc = DateTimeOffset.UtcNow,
        elapsedSeconds = Math.Round(result.Elapsed.TotalSeconds, 2),
        cancelled = result.Cancelled,
        roots = result.Roots,
        missingRoots = result.MissingRoots,
        stats = result.Stats,
        summary,
        groups = groups.Select(g => new
        {
            key = g.Key,
            keyKind = g.KeyKind,
            count = g.Clones.Count,
            clones = g.Clones.Select(Clone),
        }),
        localOnly = result.Clones.Where(c => c.IsLocalOnly).Select(Clone),
        unreadable = result.Clones.Where(c => c.Error is not null).Select(Clone),
    };

    private static object Clone(CloneInfo c) => new
    {
        path = c.Path,
        kind = c.Kind,
        gitDir = c.GitDir,
        selectedRemote = c.Selected?.Name,
        multipleRemotes = c.HasMultipleRemotes,
        remotes = c.Remotes.Select(r => new
        {
            name = r.Name,
            url = r.Url,
            key = r.Normalized.Key,
            keyKind = r.Normalized.Kind,
            reason = r.Normalized.Reason,
        }),
        error = c.Error,
    };
}
