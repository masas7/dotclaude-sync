using System.Net;
using DotClaudeSync.Core.Api;
using DotClaudeSync.Core.Config;
using DotClaudeSync.Core.Push;
using DotClaudeSync.Core.Scanning;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Core.Tests;

public sealed class PushTests : IDisposable
{
    private const string RepoUrl = "https://github.com/example-org/example-repo.git";
    private const string RepoKey = "github.com/example-org/example-repo";
    private const string DeviceId = "11111111-1111-1111-1111-111111111111";

    private readonly TempTree _t = new();
    private readonly FakeSyncServer _server = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    public void Dispose() => _t.Dispose();

    private string ConfigDir => Path.Combine(_t.Root, "config");

    private SyncStateStore Store => new(ConfigDir);

    private static string Claude(string relative) => Path.Combine("home", ".claude", relative);

    private string Memory(string clonePath, string file, string content) =>
        _t.File(Path.Combine("home", ".claude", "projects", MemoryFolderName.FromPath(clonePath), "memory", file), content);

    private sealed class NothingTracked : ITrackedFileChecker
    {
        public TrackedCheckResult Check(string workDir, IReadOnlyList<string> relativePaths) => new(new HashSet<string>(), null);
    }

    private SyncTargetReport Collect(bool includeClones = true)
    {
        var src = Path.Combine(_t.Root, "src");
        IReadOnlyList<Git.CloneInfo> clones = [];
        if (includeClones && Directory.Exists(src))
        {
            var scan = new ScanOptions();
            scan.Roots.Add(src);
            clones = CloneScanner.Scan(scan).Clones;
        }

        return SyncTargetCollector.Collect(
            new SyncTargetOptions { ClaudeDir = Path.Combine(_t.Root, "home", ".claude"), TrackedChecker = new NothingTracked() },
            clones);
    }

    private DotClaudeSyncApiClient Client()
    {
        var far = _time.GetUtcNow().AddDays(30);
        var tokens = new StoredTokens("session-1", "refresh-1", far, "access-1", far);
        return new DotClaudeSyncApiClient(new HttpClient(_server), new Uri(FakeSyncServer.BaseUrl), new InMemoryTokenStore(tokens), _time)
        {
            DeviceId = DeviceId,
        };
    }

    private Task<PushResult> Push(SyncTargetReport? report = null, bool dryRun = false, SyncChoices? choices = null, int maxItems = 500, long maxBytes = 4 * 1024 * 1024) =>
        new PushRunner(dryRun ? null : Client(), Store, new PushOptions
        {
            DryRun = dryRun,
            MaxItemsPerRequest = maxItems,
            MaxContentBytesPerRequest = maxBytes,
            Time = _time,
        }).RunAsync(report ?? Collect(), FakeSyncServer.BaseUrl, DeviceId, choices);

    private FileSyncState StateOf(string relativePath) =>
        Store.Load().Files.Single(f => f.RelativePath == relativePath);

    // ---- what is sent ------------------------------------------------------------------------

    [Fact]
    public async Task First_push_sends_everything_with_base_version_0_and_reports_the_clones()
    {
        _t.File(Claude("CLAUDE.md"), "# me\r\n");
        _t.File(Claude("settings.json"), "{\"theme\":\"dark\",\"hooks\":{\"Stop\":[]},\"statusLine\":{}}");
        var clone = _t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        _t.File(Path.Combine("src", "repo", "CLAUDE.local.md"), "local\n");
        Memory(clone, "MEMORY.md", "memory\n");

        var r = await Push();

        Assert.Equal(["devices/me/clones", "files/versions"], _server.Requests.Select(q => q.Path));
        Assert.All(_server.Requests, q => Assert.Equal(DeviceId, q.DeviceId));
        var reported = _server.Requests[0].Json!["clones"]!.AsArray().Single()!;
        Assert.Equal(RepoKey, (string?)reported["canonicalUrl"]);
        Assert.Equal(clone, (string?)reported["localPath"]);
        Assert.Equal("Clone", (string?)reported["cloneKind"]);

        var items = _server.UploadedItems.ToList();
        Assert.Equal(4, items.Count);
        Assert.All(items, i => Assert.Equal(0, (int)i["baseVersionNo"]!));
        Assert.All(items, i => Assert.False((bool)i["isTombstone"]!));

        var settings = items.Single(i => (string?)i["relativePath"] == "settings.json");
        Assert.Equal("{\"theme\":\"dark\"}", (string?)settings["content"]!["text"]);
        Assert.Equal("# me\n", (string?)items.Single(i => (string?)i["relativePath"] == "CLAUDE.md")["content"]!["text"]);

        var memory = items.Single(i => (string?)i["syncScope"] == "ProjectMemory");
        Assert.Equal(_server.RepositoryId(RepoKey), (string?)memory["repositoryId"]);
        Assert.Equal(_server.CloneId(clone), (string?)memory["deviceRepositoryId"]);

        Assert.Equal(4, r.Accepted[UploadKind.New]);
        Assert.Equal(4, Store.Load().Files.Count);
    }

    [Fact]
    public async Task Unchanged_files_are_not_sent_again_and_changed_ones_carry_the_known_version()
    {
        _t.File(Claude("CLAUDE.md"), "# v1\n");
        _t.File(Claude(Path.Combine("agents", "a.md")), "agent\n");
        await Push();
        _server.Requests.Clear();

        var second = await Push();
        Assert.Empty(_server.Uploads);
        Assert.Equal(2, second.Plan.Unchanged);
        Assert.Empty(second.Plan.Uploads);

        // Only the line endings change: same content in the server's form, so still not sent.
        _t.File(Claude(Path.Combine("agents", "a.md")), "agent\r\n");
        _t.File(Claude("CLAUDE.md"), "# v2\n");
        var third = await Push();

        var item = Assert.Single(_server.UploadedItems);
        Assert.Equal("CLAUDE.md", (string?)item["relativePath"]);
        Assert.Equal(1, (int)item["baseVersionNo"]!);
        Assert.Equal(1, third.Accepted[UploadKind.Changed]);
        Assert.Equal(2, StateOf("CLAUDE.md").VersionNo);
    }

    // ---- state after the results -------------------------------------------------------------

    [Fact]
    public async Task State_follows_Accepted_Identical_and_Conflict()
    {
        _t.File(Claude("CLAUDE.md"), "# mine\n");
        _t.File(Claude("keybindings.json"), "{}");
        _t.File(Claude(Path.Combine("agents", "same.md")), "same\n");
        var conflictFile = _server.Seed("UserGlobal", null, "CLAUDE.md", "# theirs\n", versionNo: 3);
        var identicalFile = _server.Seed("UserGlobal", null, "agents/same.md", "same\n", versionNo: 5);

        var r = await Push();

        Assert.Equal(1, r.AcceptedTotal);
        Assert.Equal(1, r.Identical);
        var conflict = Assert.Single(r.Conflicts);
        Assert.Equal("CLAUDE.md", conflict.Upload.Key.RelativePath);

        var accepted = StateOf("keybindings.json");
        Assert.Equal(1, accepted.VersionNo);
        Assert.Null(accepted.ConflictId);

        var identical = StateOf("agents/same.md");
        Assert.Equal(5, identical.VersionNo);
        Assert.Equal(identicalFile.SyncFileId, identical.SyncFileId);
        Assert.Equal(identicalFile.Hash, identical.ContentHash);

        var conflicted = StateOf("CLAUDE.md");
        Assert.Equal(0, conflicted.VersionNo); // not advanced
        Assert.Equal(conflictFile.SyncFileId, conflicted.SyncFileId);
        Assert.Equal(conflictFile.Conflicts.Single(), conflicted.ConflictId);
        Assert.Equal(ContentNormalizer.HashHex("# mine\n"u8), conflicted.ContentHash);

        // The same content is not sent again while the conflict is open.
        _server.Requests.Clear();
        var again = await Push();
        Assert.Empty(_server.Uploads);
        Assert.Equal(1, again.Plan.PendingConflicts);

        // Edited again: sent with the version it was based on (still 0), and the conflict grows.
        _t.File(Claude("CLAUDE.md"), "# mine, edited\n");
        await Push();
        Assert.Equal(0, (int)Assert.Single(_server.UploadedItems)["baseVersionNo"]!);
        Assert.Equal(2, conflictFile.Conflicts.Count);
    }

    [Fact]
    public async Task State_of_another_server_or_device_is_ignored()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        Store.Save(new SyncState
        {
            ServerUrl = "https://other.example.com/api/v1/",
            DeviceId = DeviceId,
            Files = [new FileSyncState { Scope = SyncScope.UserGlobal, RelativePath = "CLAUDE.md", SyncFileId = "x", VersionNo = 9, ContentHash = ContentNormalizer.HashHex("# me\n"u8) }],
        });

        await Push();

        Assert.Equal(0, (int)Assert.Single(_server.UploadedItems)["baseVersionNo"]!);
        Assert.Equal(FakeSyncServer.BaseUrl, Store.Load().ServerUrl);
    }

    [Fact]
    public async Task Missing_results_are_not_recorded_and_are_sent_again()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        _server.Override = q => q.Path == "files/versions"
            ? FakeSyncServer.Json(System.Text.Json.Nodes.JsonNode.Parse("""{"results":[{"clientRef":"nope","outcome":"Accepted","syncFileId":"00000000-0000-0000-0000-000000000000","currentVersionNo":1}]}""")!)
            : null;

        var r = await Push();

        Assert.Equal(1, r.MissingResults);
        Assert.Empty(Store.Load().Files);
        _server.Override = null;
        await Push();
        Assert.Equal(2, _server.Uploads.Count());
    }

    // ---- deletions ---------------------------------------------------------------------------

    [Fact]
    public async Task A_deletion_of_a_file_the_server_does_not_have_drops_it_from_the_state()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        Store.Save(new SyncState
        {
            ServerUrl = FakeSyncServer.BaseUrl,
            DeviceId = DeviceId,
            Files = [new FileSyncState { Scope = SyncScope.UserGlobal, RelativePath = "agents/lost.md", SyncFileId = "11111111-1111-1111-1111-111111111111", VersionNo = 1, ContentHash = ContentNormalizer.HashHex("lost\n"u8) }],
        });
        _server.Override = q =>
        {
            if (q.Path != "files/versions")
            {
                return null;
            }

            var results = new System.Text.Json.Nodes.JsonArray();
            foreach (var i in q.Json!["items"]!.AsArray())
            {
                var tomb = (bool)i!["isTombstone"]!;
                results.Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["clientRef"] = (string?)i["clientRef"],
                    ["outcome"] = tomb ? "Identical" : "Accepted",
                    ["syncFileId"] = tomb ? "00000000-0000-0000-0000-000000000000" : "22222222-2222-2222-2222-222222222222",
                    ["versionNo"] = tomb ? null : 1,
                    ["currentVersionNo"] = tomb ? 0 : 1,
                });
            }

            return FakeSyncServer.Json(new System.Text.Json.Nodes.JsonObject { ["results"] = results });
        };

        var r = await Push();

        Assert.True((bool)_server.UploadedItems.Single(i => (string?)i["relativePath"] == "agents/lost.md")["isTombstone"]!);
        Assert.Equal(1, r.Identical);
        Assert.Equal(0, r.MissingResults);
        Assert.Equal(["CLAUDE.md"], Store.Load().Files.Select(f => f.RelativePath));
    }

    [Fact]
    public async Task A_deleted_file_is_sent_as_a_tombstone_with_its_version()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        var gone = _t.File(Claude(Path.Combine("agents", "old.md")), "old\n");
        var clone = _t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        Memory(clone, "MEMORY.md", "index\n");
        var fact = Memory(clone, "fact.md", "fact\n");
        await Push();
        _server.Requests.Clear();

        File.Delete(gone);
        File.Delete(fact);
        var r = await Push();

        var items = _server.UploadedItems.ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, i =>
        {
            Assert.True((bool)i["isTombstone"]!);
            Assert.Null(i["content"]);
            Assert.Equal(1, (int)i["baseVersionNo"]!);
        });
        Assert.Equal(2, r.Accepted[UploadKind.Deleted]);
        Assert.True(StateOf("agents/old.md").IsTombstone);
        Assert.Equal(2, StateOf("fact.md").VersionNo);

        // Not sent twice; coming back is sent on top of the tombstone.
        _server.Requests.Clear();
        await Push();
        Assert.Empty(_server.Uploads);
        _t.File(Claude(Path.Combine("agents", "old.md")), "back\n");
        var back = await Push();
        Assert.Equal(2, (int)Assert.Single(_server.UploadedItems)["baseVersionNo"]!);
        Assert.Equal(1, back.Accepted[UploadKind.Recreated]);
    }

    [Fact]
    public async Task Files_of_a_vanished_clone_are_not_taken_as_deleted()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        var clone = _t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        _t.File(Path.Combine("src", "repo", "CLAUDE.local.md"), "local\n");
        Memory(clone, "MEMORY.md", "index\n");
        await Push();
        _server.Requests.Clear();

        // The clone is not found any more (moved, or its disk is not connected).
        var r = await Push(Collect(includeClones: false));

        Assert.Empty(_server.Uploads);
        Assert.Equal(2, r.Plan.KeptDeletions.Count);
        Assert.All(r.Plan.KeptDeletions, k => Assert.Equal(KeptReason.CloneNotFound, k.Reason));
        Assert.False(StateOf("MEMORY.md").IsTombstone);
    }

    [Fact]
    public async Task An_empty_or_missing_memory_folder_or_claude_folder_is_not_taken_as_deleted()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        var clone = _t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        var memory = Memory(clone, "MEMORY.md", "index\n");
        await Push();
        _server.Requests.Clear();

        Directory.Delete(Path.GetDirectoryName(memory)!, recursive: true);
        Directory.Delete(Path.Combine(_t.Root, "home", ".claude"), recursive: true);
        var r = await Push();

        Assert.Empty(_server.Uploads);
        Assert.Equal(2, r.Plan.KeptDeletions.Count);
        Assert.All(r.Plan.KeptDeletions, k => Assert.Equal(KeptReason.ScopeEmpty, k.Reason));
    }

    [Fact]
    public async Task The_last_local_file_of_a_clone_that_is_still_there_is_deleted()
    {
        var clone = _t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        var local = _t.File(Path.Combine("src", "repo", "CLAUDE.local.md"), "local\n");
        await Push();
        _server.Requests.Clear();

        File.Delete(local);
        await Push();

        var item = Assert.Single(_server.UploadedItems);
        Assert.True((bool)item["isTombstone"]!);
        Assert.Equal(_server.CloneId(clone), (string?)item["deviceRepositoryId"]);
    }

    [Fact]
    public async Task A_file_that_is_still_there_but_no_longer_sent_is_not_deleted()
    {
        var skill = _t.File(Claude(Path.Combine("skills", "s", "SKILL.md")), "mine\n");
        await Push();
        _server.Requests.Clear();

        // A tool takes the folder over: it stops being sent, but it was not deleted.
        _t.File(Claude(Path.Combine("skills", "s", ".tool-metadata")), "{}");
        var r = await Push();

        Assert.True(File.Exists(skill));
        Assert.Empty(_server.Uploads);
        Assert.Empty(r.Plan.KeptDeletions);
        Assert.Equal(2, r.Plan.Skipped[PushSkipKind.ToolInstalledSkill]); // SKILL.md and the marker
    }

    // ---- batches -----------------------------------------------------------------------------

    [Fact]
    public async Task Uploads_are_split_into_requests_of_at_most_500()
    {
        for (var i = 0; i < 1201; i++)
        {
            _t.File(Claude(Path.Combine("commands", $"c{i:D4}.md")), $"command {i}\n");
        }

        var r = await Push();

        Assert.Equal([500, 500, 201], _server.Uploads.Select(q => q.Json!["items"]!.AsArray().Count));
        Assert.Equal(1201, r.Accepted[UploadKind.New]);
        Assert.Equal(1201, Store.Load().Files.Count);
        Assert.Equal(1201, _server.UploadedItems.Select(i => (string?)i["clientRef"]).Distinct().Count());
    }

    [Fact]
    public async Task Uploads_are_split_by_size_too_and_a_413_halves_the_request()
    {
        for (var i = 0; i < 6; i++)
        {
            _t.File(Claude(Path.Combine("commands", $"c{i}.md")), new string('x', 99) + "\n"); // 100 bytes
        }

        await Push(maxBytes: 250);
        Assert.Equal([2, 2, 2], _server.Uploads.Select(q => q.Json!["items"]!.AsArray().Count));

        // The server refuses anything with more than one item.
        for (var i = 0; i < 6; i++)
        {
            _t.File(Claude(Path.Combine("commands", $"c{i}.md")), new string('y', 99) + "\n");
        }

        _server.Requests.Clear();
        _server.Override = q => q.Path == "files/versions" && q.Json!["items"]!.AsArray().Count > 1
            ? FakeSyncServer.Problem(HttpStatusCode.RequestEntityTooLarge, "Too large")
            : null;
        var r = await Push();
        Assert.Equal(6, r.Accepted[UploadKind.Changed]);
        Assert.Equal(6, _server.Uploads.Count(q => q.Json!["items"]!.AsArray().Count == 1));
    }

    // ---- what is not sent --------------------------------------------------------------------

    [Fact]
    public async Task Tool_installed_skills_are_left_out_without_being_read()
    {
        _t.File(Claude(Path.Combine("skills", "mine", "SKILL.md")), "mine\n");
        _t.File(Claude(Path.Combine("skills", "mine", ".gitignore")), "node_modules\n");
        _t.File(Claude(Path.Combine("skills", "aws-x", ".aws-skill-metadata")), "{}");
        var locked = _t.File(Claude(Path.Combine("skills", "aws-x", "SKILL.md")), "tool\n");
        _t.File(Claude(Path.Combine("skills", "aws-x", "ref", "deep.md")), "tool\n");
        _t.File(Claude(Path.Combine("skills", "mt-y", ".mt-owned")), "");
        _t.File(Claude(Path.Combine("skills", "mt-y", "SKILL.md")), "tool\n");
        _t.File(Claude(Path.Combine("skills", "synced", "z", "SKILL.md")), "synced\n");
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var report = Collect();
        var r = await Push(report);

        Assert.Equal(["skills/mine/.gitignore", "skills/mine/SKILL.md"], _server.UploadedItems.Select(i => (string)i["relativePath"]!).Order(StringComparer.Ordinal));
        Assert.Equal(5, r.Plan.Skipped[PushSkipKind.ToolInstalledSkill]);
        Assert.Equal(2, report.Summary.ToolInstalledSkillFolders);
        Assert.Equal(".aws-skill-metadata", report.Files.Single(f => f.RelativePath == "skills/aws-x/SKILL.md").SkipDetail);
        Assert.Null(SyncTargetCollector.FindToolSkillMarker(Path.Combine(_t.Root, "home", ".claude", "skills", "mine")));
    }

    [Fact]
    public async Task Files_chosen_on_the_first_run_are_not_sent_until_chosen()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        _t.File(Claude("review.md"), "read me\n");
        var outer = _t.Clone(Path.Combine("src", "outer"), ("origin", "https://github.com/example-org/outer.git"));
        var nested = _t.Clone(Path.Combine("src", "outer", "vendor", "inner"), ("origin", "https://github.com/example-org/inner.git"));
        _t.File(Path.Combine("src", "outer", "vendor", "inner", "CLAUDE.local.md"), "inner\n");
        Memory(nested, "MEMORY.md", "inner memory\n");

        // Opened in a subfolder of the outer clone.
        _t.File(Path.Combine("home", ".claude", "projects", MemoryFolderName.FromPath(outer) + "-docs", "memory", "MEMORY.md"), "docs\n");

        var r = await Push();

        Assert.Equal(["CLAUDE.md"], _server.UploadedItems.Select(i => (string)i["relativePath"]!));
        Assert.Equal(4, r.Plan.Skipped[PushSkipKind.NotChosen]); // review.md, the nested clone's 2, the subfolder memory
        var reported = _server.Requests[0].Json!["clones"]!.AsArray().Select(c => (string)c!["localPath"]!);
        Assert.Equal([outer], reported);

        // Once chosen they go (the subfolder memory needs its own answer, not handled yet).
        _server.Requests.Clear();
        var choices = new SyncChoices(
            UserFiles: new Dictionary<string, bool> { ["review.md"] = true },
            Clones: new Dictionary<string, bool> { [nested] = true });
        var chosen = await Push(choices: choices);
        Assert.Equal(3, _server.UploadedItems.Count());
        Assert.Equal(1, chosen.Plan.Skipped[PushSkipKind.NotChosen]);

        // Chosen not to sync.
        var declined = await Push(dryRun: true, choices: new SyncChoices(UserFiles: new Dictionary<string, bool> { ["review.md"] = false }));
        Assert.Equal(1, declined.Plan.Skipped[PushSkipKind.ChosenNotToSync]);
    }

    [Fact]
    public async Task Memory_of_a_gone_folder_and_local_path_remotes_are_not_sent()
    {
        _t.File(Path.Combine("home", ".claude", "projects", "D--gone-folder", "memory", "MEMORY.md"), "old\n");
        var local = _t.Clone(Path.Combine("src", "localremote"), ("origin", "../bare/repo.git"));
        _t.File(Path.Combine("src", "localremote", "CLAUDE.local.md"), "x\n");

        var r = await Push();

        Assert.Empty(_server.Uploads);
        Assert.Equal(1, r.Plan.Skipped[PushSkipKind.MemoryWithoutFolder]);
        Assert.Equal(1, r.Plan.Skipped[PushSkipKind.LocalPathRemote]);
        Assert.Empty(_server.Requests[0].Json!["clones"]!.AsArray());
        Assert.True(Directory.Exists(local));
    }

    // ---- dry run -----------------------------------------------------------------------------

    [Fact]
    public async Task Dry_run_sends_nothing_and_writes_no_state()
    {
        _t.File(Claude("CLAUDE.md"), "# me\n");
        var clone = _t.Clone(Path.Combine("src", "repo"), ("origin", RepoUrl));
        Memory(clone, "MEMORY.md", "index\n");

        var r = await Push(dryRun: true);

        Assert.Empty(_server.Requests);
        Assert.False(File.Exists(Store.Path));
        Assert.Equal(2, r.Plan.Uploads.Count);
        Assert.All(r.Plan.Uploads, u => Assert.Equal(UploadKind.New, u.Kind));
        Assert.Equal(1, r.ClonesReported);

        // After a real push, a dry run uses the remembered clone IDs and sees only the change.
        await Push();
        var stateBytes = File.ReadAllBytes(Store.Path);
        _server.Requests.Clear();
        Memory(clone, "MEMORY.md", "index v2\n");
        var dry = await Push(dryRun: true);
        Assert.Empty(_server.Requests);
        var u = Assert.Single(dry.Plan.Uploads);
        Assert.Equal(UploadKind.Changed, u.Kind);
        Assert.Equal(1, u.BaseVersionNo);
        Assert.Equal(stateBytes, File.ReadAllBytes(Store.Path));
    }

    // ---- state file --------------------------------------------------------------------------

    [Fact]
    public void State_is_written_through_a_temporary_file_and_round_trips()
    {
        var state = new SyncState
        {
            ServerUrl = FakeSyncServer.BaseUrl,
            DeviceId = DeviceId,
            Clones = [new CloneMapping("/work/repo", RepoKey, "r", "d")],
            Files = [new FileSyncState { Scope = SyncScope.ProjectMemory, RepositoryId = "r", DeviceRepositoryId = "d", RelativePath = "MEMORY.md", SyncFileId = "f", VersionNo = 3, ContentHash = "h", ConflictId = "c" }],
        };

        Store.Save(state);
        Store.Save(state);

        Assert.Equal(["state.json"], Directory.GetFiles(ConfigDir).Select(Path.GetFileName));
        var loaded = Store.Load();
        Assert.Equal(state.Files.Single(), loaded.Files.Single());
        Assert.Equal(state.Clones.Single(), loaded.Clones.Single());
        Assert.Contains("\"scope\": \"ProjectMemory\"", File.ReadAllText(Store.Path), StringComparison.Ordinal);
    }

    [Fact]
    public void A_broken_state_file_is_reported_not_overwritten()
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Store.Path, "{ broken");

        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Equal("{ broken", File.ReadAllText(Store.Path));
    }

    [Fact]
    public void Upload_item_json_matches_the_definition()
    {
        var item = new UploadItem("1", ApiSyncScope.UserGlobal, null, "CLAUDE.md", null, 0, false, new FileContent("ab", 2, true, "日本語"));
        var json = System.Text.Json.JsonSerializer.Serialize(new UploadRequest([item]), ApiJson.Options);

        Assert.Contains("\"repositoryId\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"deviceRepositoryId\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"syncScope\":\"UserGlobal\"", json, StringComparison.Ordinal);
        Assert.Contains("\"text\":\"日本語\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("binaryBase64", json, StringComparison.Ordinal);

        var tomb = new UploadItem("2", ApiSyncScope.ProjectLocal, "r", "CLAUDE.local.md", "d", 4, true, null);
        Assert.Contains("\"content\":null", System.Text.Json.JsonSerializer.Serialize(tomb, ApiJson.Options), StringComparison.Ordinal);
    }
}
