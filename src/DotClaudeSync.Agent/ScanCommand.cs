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
                    throw new ArgumentException($"{args[i]} には値が必要です。");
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
                        Console.Error.WriteLine($"知らないオプションです: {args[i]}");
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
        Console.Error.WriteLine($"探しています: {string.Join(", ", roots)} …（Ctrl+C で中止）");

        var result = CloneScanner.Scan(options, cts.Token);
        var groups = CloneGrouping.Group(result.Clones);
        var summary = CloneGrouping.Summarize(result.Clones);

        TextReport.Write(Console.Out, result, groups, summary);

        if (jsonPath is not null)
        {
            var doc = JsonReport.Build(result, groups, summary);
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(doc, JsonReport.Options));
            Console.WriteLine($"JSON を書き出しました: {Path.GetFullPath(jsonPath)}");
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
        w.WriteLine($"== リモートごとのリポジトリ（キー {hosted.Count} 件） ==");
        foreach (var g in hosted)
        {
            WriteGroup(w, g);
        }

        var local = groups.Where(g => g.KeyKind == RemoteKeyKind.LocalPath).ToList();
        if (local.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== リモートがローカルのパス（{local.Count} 件） ==");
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
            w.WriteLine($"== 解釈できないリモートの URL（{unparsable.Count} 件） ==");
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
            w.WriteLine($"== リモートなし（ローカルだけ）（{localOnly.Count} 件） ==");
            foreach (var c in localOnly)
            {
                w.WriteLine($"  {KindLabel(c.Kind),-10} {c.Path}");
            }
        }

        var broken = result.Clones.Where(c => c.Error is not null).ToList();
        if (broken.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== 読めなかったもの（{broken.Count} 件） ==");
            foreach (var c in broken)
            {
                w.WriteLine($"  {KindLabel(c.Kind),-10} {c.Path}  ({c.Error})");
            }
        }

        if (result.MissingRoots.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("== 見つからなかった探索フォルダー ==");
            foreach (var r in result.MissingRoots)
            {
                w.WriteLine($"  {r}");
            }
        }

        var st = result.Stats;
        w.WriteLine();
        w.WriteLine("== まとめ ==");
        Row(w, 1, "作業フォルダー", $"{s.WorkingFolders}");
        Row(w, 2, "クローン", $"{s.Clones}");
        Row(w, 2, "ワークツリー", $"{s.Worktrees}");
        Row(w, 2, "サブモジュール", $"{s.Submodules}");
        Row(w, 2, "gitdir が別の場所", $"{s.SeparateGitDirs}");
        Row(w, 1, "リポジトリのキー", $"{s.Keys}（うち作業フォルダーが複数: {s.KeysWithMoreThanOneClone}）");
        Row(w, 1, "ローカルだけ", $"{s.LocalOnly}");
        Row(w, 1, "リモートが複数", $"{s.MultipleRemotes}");
        Row(w, 1, "リモートがローカルのパス", $"{s.LocalPathRemotes}");
        Row(w, 1, "解釈できない URL", $"{s.UnparsableUrls}");
        Row(w, 1, "読めなかったもの", $"{s.Broken}");
        Row(w, 1, "見たフォルダー", $"{st.DirectoriesVisited}");
        Row(w, 1, "アクセス拒否", $"{st.AccessDenied}");
        Row(w, 1, "その他のエラー", $"{st.OtherErrors}");
        Row(w, 1, "たどらなかったリンク", $"{st.ReparsePointsSkipped}");
        Row(w, 1, "名前で飛ばしたもの", $"{st.SkippedByName}");
        Row(w, 1, "見つからなかった探索フォルダー", $"{result.MissingRoots.Count}");
        Row(w, 1, "かかった時間", $"{result.Elapsed.TotalSeconds:F1} 秒{(result.Cancelled ? "（中止）" : string.Empty)}");
    }

    // The longest label (15 full-width characters) plus its indent and two spaces.
    private const int LabelColumn = 34;

    /// <summary>A summary line; values start at the same column whatever the label's width.</summary>
    private static void Row(TextWriter w, int level, string label, string value)
    {
        var indent = new string(' ', level * 2);
        w.WriteLine($"{indent}{DisplayWidth.PadRight(label, LabelColumn - indent.Length)}{value}");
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
                notes.Add($"リモート '{sel.Name}'");
            }

            if (c.HasMultipleRemotes)
            {
                notes.Add($"リモート {c.Remotes.Count} 個: {string.Join(", ", c.Remotes.Select(r => r.Name))}");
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
