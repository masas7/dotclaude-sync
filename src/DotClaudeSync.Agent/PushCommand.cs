using System.Diagnostics;
using DotClaudeSync.Core.Api;
using DotClaudeSync.Core.Config;
using DotClaudeSync.Core.Push;
using DotClaudeSync.Core.Scanning;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Agent;

/// <summary><c>dotclaude-sync push [--dry-run]</c>: sends this machine's changed files to the server.</summary>
internal static class PushCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        var options = new ScanOptions();
        var dryRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--root" or "--skip":
                    if (i + 1 >= args.Length)
                    {
                        Console.Error.WriteLine($"{args[i]} には値が要ります。");
                        return 1;
                    }

                    if (args[i] == "--root")
                    {
                        options.Roots.Add(args[++i]);
                    }
                    else
                    {
                        options.SkipNames.Add(args[++i]);
                    }

                    break;
                default:
                    Console.Error.WriteLine($"知らないオプションです: {args[i]}");
                    PrintUsage();
                    return 1;
            }
        }

        var configDir = ConfigPaths.Resolve();
        var settingsStore = new SettingsStore(configDir);
        AgentSettings settings;
        try
        {
            settings = settingsStore.Load();
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        Uri? baseUrl = null;
        var tokenStore = new SecretFileTokenStore(SecretFile.ForCurrentOs(configDir));
        if (!dryRun)
        {
            if (!DotClaudeSyncApiClient.TryParseBaseUrl(settings.ServerUrl, out var parsed) || settings.DeviceId is null)
            {
                Console.Error.WriteLine("ログインしていません。`dotclaude-sync login --server <url>` を先に実行してください。");
                return 1;
            }

            baseUrl = parsed;
        }

        options.GlobalInsteadOf.AddRange(CloneScanner.LoadGlobalInsteadOf());
        using var cts = AuthCommands.CancelOnCtrlC();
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

        var stateStore = new SyncStateStore(configDir);
        using var http = AuthCommands.NewHttpClient();
        var client = baseUrl is null ? null : new DotClaudeSyncApiClient(http, baseUrl, tokenStore) { DeviceId = settings.DeviceId };
        var runner = new PushRunner(client, stateStore, new PushOptions { DryRun = dryRun });

        if (!dryRun && settings.Choices is null)
        {
            // The place for the first-run choices; there is no screen to fill it yet.
            settings = settings with { Choices = new SyncChoices(new Dictionary<string, bool>(), new Dictionary<string, bool>(), new Dictionary<string, string?>()) };
            settingsStore.Save(settings);
        }

        PushResult result;
        try
        {
            if (!dryRun)
            {
                Console.Error.WriteLine($"送っています: {baseUrl}");
            }

            result = await runner.RunAsync(report, baseUrl?.ToString() ?? settings.ServerUrl, settings.DeviceId, settings.Choices, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("止めました。送り終えた分は同期の状態に記録してあります。");
            return 130;
        }
        catch (Exception ex) when (AuthCommands.IsReportable(ex))
        {
            Console.Error.WriteLine($"送れませんでした: {AuthCommands.Explain(ex)}");
            Console.Error.WriteLine("送り終えた分は同期の状態に記録してあります。もう一度実行すると、残りを送ります。");
            return 1;
        }

        sw.Stop();
        PushTextReport.Write(Console.Out, result, report, sw.Elapsed);
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            使い方:
              dotclaude-sync push [--dry-run] [--root <path>]... [--skip <name>]...

            このマシンの同期の対象のうち、前回送ったときから変わったファイルをサーバーへ送ります。
            先に `dotclaude-sync login` が要ります（--dry-run を除く）。

              --dry-run       何を送るかを出すだけです。サーバーへは何も送りません（クローンの報告もしません）。
                              同期の状態も書き換えません。ログインしていなくても使えます。
              --root <path>   クローンを探すフォルダー（くり返せます）。既定は scan と同じです。
              --skip <name>   探さないフォルダー名を足します（くり返せます）。

            送ったあとの状態は、設定フォルダーの state.json に記録します。
            ~/.claude の場所は環境変数 CLAUDE_CONFIG_DIR で、設定フォルダーは DOTCLAUDE_SYNC_CONFIG_DIR で変えられます。
            """);
    }
}

internal static class PushTextReport
{
    public static void Write(TextWriter w, PushResult r, SyncTargetReport report, TimeSpan elapsed)
    {
        var plan = r.Plan;
        if (r.DryRun)
        {
            w.WriteLine();
            w.WriteLine($"== 送る予定のファイル（{plan.Uploads.Count} 件）==");
            foreach (var u in plan.Uploads)
            {
                w.WriteLine($"  {KindLabel(u.Kind),-4}  {Describe(u)}");
            }
        }
        else if (r.Conflicts.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== ぶつかったファイル（{r.Conflicts.Count} 件）==");
            foreach (var c in r.Conflicts)
            {
                w.WriteLine($"  {Describe(c.Upload)}  （ぶつかりの ID: {c.ConflictId ?? "不明"}）");
            }
        }

        if (plan.KeptDeletions.Count > 0)
        {
            w.WriteLine();
            w.WriteLine($"== 見つからないが、消したとはみなさなかったファイル（{plan.KeptDeletions.Count} 件）==");
            foreach (var k in plan.KeptDeletions)
            {
                var e = k.Entry;
                w.WriteLine($"  {ScopeShort(e.Scope)}  {(e.CanonicalUrl is null ? "" : e.CanonicalUrl + "  ")}{e.RelativePath}  （{KeptLabel(k.Reason)}）");
            }
        }

        w.WriteLine();
        w.WriteLine("== 集計 ==");
        if (r.DryRun)
        {
            var bytes = plan.Uploads.Sum(u => u.File?.NormalizedSize ?? 0);
            w.WriteLine($"  送る予定です: {plan.Uploads.Count} 件（{Breakdown(plan.Uploads.GroupBy(u => u.Kind).ToDictionary(g => g.Key, g => g.Count()))}。そろえたあと {FilesTextReport.Size(bytes)}）");
            w.WriteLine($"  報告する予定のクローン: {r.ClonesReported} か所");
        }
        else
        {
            w.WriteLine($"  クローンを報告しました: {r.ClonesReported} か所");
            w.WriteLine($"  送りました: {r.AcceptedTotal} 件（{Breakdown(r.Accepted)}）");
            w.WriteLine($"  同じでした: {r.Identical} 件");
            w.WriteLine($"  ぶつかり: {r.Conflicts.Count} 件");
            if (r.MissingResults > 0)
            {
                w.WriteLine($"  サーバーから結果が返らなかったもの: {r.MissingResults} 件（次に実行したとき、もう一度送ります）");
            }

            w.WriteLine($"  要求の回数: {r.Requests} 回（中身 {FilesTextReport.Size(r.BytesSent)}）");
        }

        w.WriteLine($"  変わっていないので送りませんでした: {plan.Unchanged + r.UnchangedAtSend} 件");
        if (plan.PendingConflicts > 0)
        {
            w.WriteLine($"    うち、前からのぶつかりが解かれていないもの: {plan.PendingConflicts} 件");
        }

        plan.Skipped.TryGetValue(PushSkipKind.NotChosen, out var notChosen);
        w.WriteLine($"  選んでいないので送りませんでした: {notChosen} 件");

        var other = plan.Skipped.Where(kv => kv.Key != PushSkipKind.NotChosen)
            .Concat(r.SkippedAtSend)
            .GroupBy(kv => kv.Key)
            .Select(g => (Kind: g.Key, Count: g.Sum(kv => kv.Value)))
            .OrderBy(x => x.Kind)
            .ToList();
        w.WriteLine($"  そのほかの理由で送りませんでした: {other.Sum(x => x.Count)} 件");
        foreach (var (kind, count) in other)
        {
            var extra = kind == PushSkipKind.ToolInstalledSkill ? $"（{report.Summary.ToolInstalledSkillFolders} フォルダー）" : "";
            w.WriteLine($"    {SkipLabel(kind)}: {count} 件{extra}");
        }

        if (plan.KeptDeletions.Count > 0)
        {
            var byReason = plan.KeptDeletions.GroupBy(k => k.Reason).Select(g => $"{KeptLabel(g.Key)} {g.Count()}");
            w.WriteLine($"  消したとはみなしませんでした: {plan.KeptDeletions.Count} 件（{string.Join("・", byReason)}）");
        }

        w.WriteLine($"  かかった時間: {elapsed.TotalSeconds:F1} 秒");
        if (r.DryRun)
        {
            w.WriteLine();
            w.WriteLine("--dry-run なので、サーバーへは何も送っていません。");
        }
    }

    private static string Describe(PlannedUpload u)
    {
        var where = u.Key.Scope == SyncScope.UserGlobal ? "" : $"{u.CanonicalUrl}  ";
        var clone = u.LocalPath is null ? "" : $"  （{u.LocalPath}）";
        return $"{ScopeShort(u.Key.Scope)}  {where}{u.Key.RelativePath}{clone}";
    }

    private static string Breakdown(IReadOnlyDictionary<UploadKind, int> counts) =>
        string.Join("・", Enum.GetValues<UploadKind>().Select(k => $"{KindLabel(k)} {counts.GetValueOrDefault(k)}"));

    private static string KindLabel(UploadKind k) => k switch
    {
        UploadKind.New => "新規",
        UploadKind.Changed => "変更",
        UploadKind.Recreated => "復活",
        _ => "削除",
    };

    private static string ScopeShort(SyncScope s) => s switch
    {
        SyncScope.ProjectMemory => "メモリー",
        SyncScope.ProjectLocal => "CLAUDE.local.md",
        _ => "ユーザー全体",
    };

    private static string KeptLabel(KeptReason r) => r switch
    {
        KeptReason.CloneNotFound => "クローンが見つからない",
        _ => "フォルダーごと見えない",
    };

    private static string SkipLabel(PushSkipKind k) => k switch
    {
        PushSkipKind.ToolInstalledSkill => "ツールが入れたスキル",
        PushSkipKind.NotChosen => "初回に選ぶもの（まだ選んでいない）",
        PushSkipKind.ChosenNotToSync => "送らないと選んだもの",
        PushSkipKind.MemoryWithoutFolder => "元のフォルダーが見つからないメモリー",
        PushSkipKind.TrackingUnknown => "git に入っているか確かめられない CLAUDE.local.md（git が無いなど）",
        PushSkipKind.LocalPathRemote => "リモートがローカルのパスのクローン",
        PushSkipKind.TrackedByGit => "git に入っている",
        PushSkipKind.TooLarge => $"大きすぎる（{SyncTargetLimits.MaxFileBytes / 1024 / 1024} MiB 超）",
        PushSkipKind.NotText => "テキストでない",
        PushSkipKind.InvalidJson => "JSON として読めない settings.json",
        PushSkipKind.Unreadable => "読めない",
        PushSkipKind.WorktreeMemory => "worktree のメモリー（元のリポジトリと共有）",
        PushSkipKind.Submodule => "サブモジュール",
        PushSkipKind.OtherUnlinked => "どのリポジトリにも結びつかない（リモートが無いなど）",
        PushSkipKind.NoCloneId => "サーバーからクローンの ID がもらえなかった",
        PushSkipKind.RejectedAsTooLarge => "サーバーが大きすぎると返した",
        _ => k.ToString(),
    };
}
