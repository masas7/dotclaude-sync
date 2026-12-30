using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotClaudeSync.Core.Scanning;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Agent;

/// <summary><c>dotclaude-sync files</c>: lists the files to sync and their hashes. Read-only.</summary>
internal static class FilesCommand
{
    public static int Run(string[] args)
    {
        var options = new ScanOptions();
        string? jsonPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "-h" or "--help")
            {
                PrintUsage();
                return 0;
            }

            if (args[i] is not ("--root" or "--skip" or "--json"))
            {
                Console.Error.WriteLine($"知らないオプションです: {args[i]}");
                PrintUsage();
                return 1;
            }

            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"{args[i]} には値が要ります。");
                return 1;
            }

            var value = args[++i];
            switch (args[i - 1])
            {
                case "--root":
                    options.Roots.Add(value);
                    break;
                case "--skip":
                    options.SkipNames.Add(value);
                    break;
                default:
                    jsonPath = value;
                    break;
            }
        }

        options.GlobalInsteadOf.AddRange(CloneScanner.LoadGlobalInsteadOf());

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var sw = Stopwatch.StartNew();
        var roots = options.Roots.Count > 0 ? options.Roots : CloneScanner.DefaultRoots().ToList();
        Console.Error.WriteLine($"クローンを探しています: {string.Join(", ", roots)} （Ctrl+C で止められます）");
        var scan = CloneScanner.Scan(options, cts.Token);
        if (scan.Cancelled)
        {
            Console.Error.WriteLine("止めました。");
            return 130;
        }

        var claudeDir = ClaudeDirectory.Resolve();
        Console.Error.WriteLine($"同期の対象を集めています: {claudeDir}");
        SyncTargetReport report;
        try
        {
            report = SyncTargetCollector.Collect(new SyncTargetOptions { ClaudeDir = claudeDir }, scan.Clones, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("止めました。");
            return 130;
        }

        sw.Stop();
        FilesTextReport.Write(Console.Out, report, scan, sw.Elapsed);

        if (jsonPath is not null)
        {
            var doc = FilesJsonReport.Build(report, scan, sw.Elapsed);
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(doc, FilesJsonReport.Options));
            Console.WriteLine($"JSON を書き出しました: {Path.GetFullPath(jsonPath)}");
        }

        return scan.MissingRoots.Count == scan.Roots.Count ? 2 : 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine($"""
            使い方:
              dotclaude-sync files [--root <path>]... [--skip <name>]... [--json <file>]

            同期の対象のファイルを集め、どのリポジトリのどのファイルか、そのハッシュを一覧にします。
            読むだけです。サーバーへは送らず、ファイルも書きません（--json を除く）。

              --root <path>   クローンを探すフォルダー（くり返せます）。既定は scan と同じです。
              --skip <name>   探さないフォルダー名を足します（くり返せます）。
              --json <file>   機械向けの JSON も書き出します。

            ハッシュは、テキストを UTF-8・BOM なし・改行 LF にそろえてから取る SHA-256 です。
            {SyncTargetLimits.MaxFileBytes / 1024 / 1024} MiB を超えるファイルとテキストでないファイルは、送らない印を付けて出します。
            ~/.claude の場所は環境変数 {ClaudeDirectory.ConfigDirVariable} で変えられます。
            """);
    }
}

internal static class FilesTextReport
{
    public static void Write(TextWriter w, SyncTargetReport r, ScanResult scan, TimeSpan elapsed)
    {
        var user = r.Files.Where(f => f.Scope == SyncScope.UserGlobal).ToList();
        w.WriteLine();
        w.WriteLine($"== ユーザー全体（UserGlobal）{r.ClaudeDir}  {user.Count} ファイル ==");
        WriteHeader(w);
        foreach (var f in user)
        {
            WriteFile(w, f, null);
        }

        foreach (var scope in new[] { SyncScope.ProjectMemory, SyncScope.ProjectLocal })
        {
            var scoped = r.Files.Where(f => f.Scope == scope).ToList();
            w.WriteLine();
            w.WriteLine($"== {ScopeLabel(scope)}  {scoped.Count} ファイル ==");
            foreach (var repo in r.Repositories)
            {
                var repoFiles = scoped.Where(f => f.CanonicalUrl == repo.CanonicalUrl).ToList();
                if (repoFiles.Count == 0)
                {
                    continue;
                }

                w.WriteLine();
                w.WriteLine($"{repo.CanonicalUrl}  （{repoFiles.Count} ファイル）");
                var numbers = WriteClones(w, repo, scope);
                WriteHeader(w);
                foreach (var f in repoFiles)
                {
                    WriteFile(w, f, numbers);
                }
            }
        }

        var noFiles = r.Repositories.Where(repo => !r.Files.Any(f => f.CanonicalUrl == repo.CanonicalUrl)).ToList();
        if (noFiles.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== 対象のファイルが無いリポジトリ（{noFiles.Count}）==");
            foreach (var repo in noFiles)
            {
                w.WriteLine($"  {repo.CanonicalUrl}  （作業フォルダー {repo.Clones.Count}）");
            }
        }

        if (r.Unlinked.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== どのリポジトリにも結びつかないファイル（{r.Unlinked.Count} か所）==");
            foreach (var u in r.Unlinked)
            {
                var where = u.Scope == SyncScope.ProjectMemory
                    ? $"projects/{u.MemoryFolderName}/memory"
                    : u.ClonePath;
                w.WriteLine();
                w.WriteLine($"{ScopeShort(u.Scope)}  {where}  （{UnlinkedLabel(u.Reason)}・{u.Files.Count} ファイル）");
                if (u.Scope == SyncScope.ProjectMemory && u.ClonePath is not null)
                {
                    w.WriteLine($"    作業フォルダー: {u.ClonePath}");
                }

                WriteHeader(w);
                foreach (var f in u.Files)
                {
                    WriteFile(w, f, null);
                }
            }
        }

        if (r.Divergent.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== 作業フォルダーごとに中身が違うファイル（{r.Divergent.Count} 組。最初の同期でぶつかる見込み）==");
            foreach (var d in r.Divergent)
            {
                w.WriteLine($"  {ScopeShort(d.Scope)}  {d.CanonicalUrl}  {d.RelativePath}  （{d.Files.Count} か所・中身 {d.DistinctContents} 種類）");
            }
        }

        var p = r.Plugins;
        w.WriteLine();
        w.WriteLine("== プラグイン（一覧だけ。本体は送りません）==");
        foreach (var m in p.Marketplaces)
        {
            w.WriteLine($"  マーケットプレイス  {m.Name}  {m.Source}");
        }

        foreach (var pl in p.Installed)
        {
            w.WriteLine($"  プラグイン          {pl.Id}  {pl.Version}");
        }

        if (p.Marketplaces.Count == 0 && p.Installed.Count == 0)
        {
            w.WriteLine("  （ありません）");
        }

        foreach (var e in p.Errors)
        {
            w.WriteLine($"  読めませんでした: {e}");
        }

        var s = r.Summary;
        w.WriteLine();
        w.WriteLine("== 集計 ==");
        w.WriteLine($"  ファイル                       {s.Files}（{Size(s.TotalBytes)}）");
        w.WriteLine($"    ユーザー全体                 {s.UserGlobalFiles}");
        w.WriteLine($"    案件のメモリー               {s.ProjectMemoryFiles}");
        w.WriteLine($"    案件の CLAUDE.local.md       {s.ProjectLocalFiles}");
        w.WriteLine($"    結びつかないもの             {s.UnlinkedFiles}（{s.UnlinkedGroups} か所）");
        w.WriteLine($"  送るもの                       {s.FilesToSend}（そろえたあと {Size(s.BytesToSend)}。結びつかないものは除く）");
        w.WriteLine($"    うち初回に選ぶもの           {s.NeedsChoice}");
        w.WriteLine($"  リポジトリ                     {s.Repositories}（作業フォルダー {s.RepositoryClones}・印付き {s.MarkedClones}）");
        w.WriteLine($"  中身が違う組                   {s.DivergentPaths}");
        w.WriteLine($"  大きすぎる（{SyncTargetLimits.MaxFileBytes / 1024 / 1024} MiB 超）        {s.TooLarge}");
        w.WriteLine($"  テキストでない                 {s.NotText}");
        w.WriteLine($"  ツールが入れたスキル           {s.ToolInstalledSkills}（{s.ToolInstalledSkillFolders} フォルダー）");
        w.WriteLine($"  そのほか送らない               {s.OtherSkipped}");
        w.WriteLine($"  たどらなかったリンク           {s.LinksNotFollowed}");
        w.WriteLine($"  探したフォルダー               {scan.Stats.DirectoriesVisited}（見つからない場所 {scan.MissingRoots.Count}）");
        w.WriteLine($"  かかった時間                   {elapsed.TotalSeconds:F1} 秒（クローンを探す {scan.Elapsed.TotalSeconds:F1} 秒）");
    }

    private static Dictionary<string, int> WriteClones(TextWriter w, SyncRepository repo, SyncScope scope)
    {
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var n = 0;
        foreach (var c in repo.Clones)
        {
            numbers[c.WorkingFolder.Path] = ++n;
            var notes = new List<string> { c.ApiCloneKind == Core.Git.CloneKind.Worktree ? "worktree" : "clone" };
            if (scope == SyncScope.ProjectMemory)
            {
                notes.Add(c.ApiCloneKind == Core.Git.CloneKind.Worktree
                    ? "メモリーは元のリポジトリと共有"
                    : c.MemoryFolderFound is { } m ? $"projects/{m}" : "メモリーなし");
            }

            notes.AddRange(MarkLabels(c.Marks));
            w.WriteLine($"    [{n}] {c.WorkingFolder.Path}  （{string.Join("・", notes)}）");
        }

        return numbers;
    }

    private static void WriteHeader(TextWriter w) =>
        w.WriteLine("    大きさ     ハッシュ      改行   BOM  所属  相対パス");

    private static void WriteFile(TextWriter w, SyncTargetFile f, Dictionary<string, int>? numbers)
    {
        var hash = f.ContentHash is { } h ? h[..12] : "-";
        var eol = f.LineEnding is { } le ? LineEndingLabel(le) : "-";
        var bom = f.HasBom switch { true => "あり", false => "-", null => "?" };
        var owner = f.ClonePath is not null && numbers is not null && numbers.TryGetValue(f.ClonePath, out var num) ? $"[{num}]" : "";
        var notes = new List<string>();
        if (f.Skip != SkipReason.None)
        {
            notes.Add("送らない: " + SkipLabel(f.Skip) + (f.SkipDetail is { } d ? $"（{d}）" : ""));
        }

        if (f.NeedsChoice)
        {
            notes.Add("初回に選ぶ");
        }

        if (f.RemovedKeys.Count > 0)
        {
            notes.Add(string.Join("・", f.RemovedKeys) + " を外してハッシュ");
        }

        var suffix = notes.Count > 0 ? $"  [{string.Join("; ", notes)}]" : "";
        w.WriteLine($"    {Size(f.Size),9}  {hash,-12}  {eol,-5}  {bom,-3}  {owner,-4}  {f.RelativePath}{suffix}");
    }

    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KiB",
        _ => $"{bytes / 1024.0 / 1024.0:F1} MiB",
    };

    private static string ScopeLabel(SyncScope s) => s switch
    {
        SyncScope.ProjectMemory => "案件のメモリー（ProjectMemory）",
        SyncScope.ProjectLocal => "案件の CLAUDE.local.md（ProjectLocal）",
        _ => "ユーザー全体（UserGlobal）",
    };

    private static string ScopeShort(SyncScope s) => s switch
    {
        SyncScope.ProjectMemory => "メモリー",
        SyncScope.ProjectLocal => "CLAUDE.local.md",
        _ => "ユーザー全体",
    };

    private static string LineEndingLabel(LineEnding e) => e switch
    {
        LineEnding.Lf => "LF",
        LineEnding.Crlf => "CRLF",
        LineEnding.Cr => "CR",
        LineEnding.Mixed => "混在",
        _ => "なし",
    };

    private static string SkipLabel(SkipReason r) => r switch
    {
        SkipReason.TooLarge => "大きすぎる",
        SkipReason.NotText => "テキストでない",
        SkipReason.InvalidJson => "JSON として読めない",
        SkipReason.Unreadable => "読めない",
        SkipReason.TrackedByGit => "git に入っている",
        SkipReason.TrackingUnknown => "git に入っているか確かめられない",
        SkipReason.ToolInstalledSkill => "ツールが入れたスキル",
        _ => r.ToString(),
    };

    private static string UnlinkedLabel(UnlinkedReason r) => r switch
    {
        UnlinkedReason.NoRemote => "リモートが無い",
        UnlinkedReason.LocalPathRemote => "リモートがローカルのパス",
        UnlinkedReason.UnparsableRemote => "リモートの URL が読めない",
        UnlinkedReason.CloneUnreadable => "git の情報が読めない",
        UnlinkedReason.Worktree => "worktree のメモリー（元のリポジトリと共有のため送らない）",
        UnlinkedReason.Submodule => "サブモジュール（送らない）",
        UnlinkedReason.NameCollision => "複数の作業フォルダーが同じ名前になる",
        UnlinkedReason.InsideClone => "作業フォルダーの中のフォルダーで開いたもの",
        UnlinkedReason.NoCloneFound => "作業フォルダーが見つからない",
        _ => r.ToString(),
    };

    internal static IEnumerable<string> MarkLabels(CloneMarks m)
    {
        if (m.HasFlag(CloneMarks.Nested))
        {
            yield return "入れ子";
        }

        if (m.HasFlag(CloneMarks.UnderHiddenFolder))
        {
            yield return "隠しフォルダーの下（道具が作ったもの？）";
        }

        if (m.HasFlag(CloneMarks.UnderCloudSyncFolder))
        {
            yield return "OneDrive などの下";
        }
    }
}

internal static class FilesJsonReport
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static object Build(SyncTargetReport r, ScanResult scan, TimeSpan elapsed) => new
    {
        schemaVersion = 1,
        os = OperatingSystem.IsWindows() ? "Windows" : "Linux",
        collectedAtUtc = DateTimeOffset.UtcNow,
        elapsedSeconds = Math.Round(elapsed.TotalSeconds, 2),
        scanSeconds = Math.Round(scan.Elapsed.TotalSeconds, 2),
        claudeDir = r.ClaudeDir,
        roots = scan.Roots,
        missingRoots = scan.MissingRoots,
        maxFileBytes = SyncTargetLimits.MaxFileBytes,
        summary = r.Summary,
        userGlobal = r.Files.Where(f => f.Scope == SyncScope.UserGlobal).Select(File),
        repositories = r.Repositories.Select(repo => new
        {
            canonicalUrl = repo.CanonicalUrl,
            displayUrl = repo.DisplayUrl,
            clones = repo.Clones.Select(c => new
            {
                localPath = c.WorkingFolder.Path,
                cloneKind = c.ApiCloneKind,
                memoryFolderName = c.MemoryFolderName,
                memoryFolderFound = c.MemoryFolderFound,
                marks = FilesTextReport.MarkLabels(c.Marks).Any() ? c.Marks.ToString().Split(", ") : null,
            }),
            files = r.Files.Where(f => f.CanonicalUrl == repo.CanonicalUrl).Select(File),
        }),
        unlinked = r.Unlinked.Select(u => new
        {
            syncScope = u.Scope,
            reason = u.Reason,
            memoryFolderName = u.MemoryFolderName,
            localPath = u.ClonePath,
            files = u.Files.Select(File),
        }),
        divergent = r.Divergent.Select(d => new
        {
            syncScope = d.Scope,
            canonicalUrl = d.CanonicalUrl,
            relativePath = d.RelativePath,
            distinctContents = d.DistinctContents,
            copies = d.Files.Select(f => new { localPath = f.ClonePath, contentHash = f.ContentHash }),
        }),
        plugins = r.Plugins,
    };

    private static object File(SyncTargetFile f) => new
    {
        syncScope = f.Scope,
        relativePath = f.RelativePath,
        localPath = f.ClonePath,
        fullPath = f.FullPath,
        size = f.Size,
        contentSize = f.NormalizedSize,
        contentHash = f.ContentHash,
        isText = f.IsText,
        lineEnding = f.LineEnding,
        hasBom = f.HasBom,
        wouldSend = f.WouldSend,
        skip = f.Skip == SkipReason.None ? (SkipReason?)null : f.Skip,
        skipDetail = f.SkipDetail,
        needsChoice = f.NeedsChoice ? true : (bool?)null,
        removedKeys = f.RemovedKeys.Count > 0 ? f.RemovedKeys : null,
    };
}
