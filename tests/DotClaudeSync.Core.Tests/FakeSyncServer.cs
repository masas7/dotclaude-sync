using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DotClaudeSync.Core.Tests;

/// <summary>
/// An in-process stand-in for API-REPO01 and API-SYNC02 with the rules of the API definition:
/// <c>baseVersionNo</c> equal to the current version → Accepted, same hash → Identical, otherwise Conflict.
/// Authentication is not checked here (see <see cref="FakeAuthServer"/>).
/// </summary>
internal sealed class FakeSyncServer : HttpMessageHandler
{
    public const string BaseUrl = "https://sync.example.com/api/v1/";
    private const string Prefix = "/api/v1/";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _repositoryIds = [];
    private readonly Dictionary<string, string> _cloneIds = [];

    public sealed class ServerFile
    {
        public required string SyncFileId { get; init; }

        public int VersionNo { get; set; }

        public string? Hash { get; set; }

        public string? Text { get; set; }

        public bool IsTombstone { get; set; }

        public List<string> Conflicts { get; } = [];
    }

    /// <summary>Files by (scope, repositoryId, relativePath).</summary>
    public Dictionary<(string Scope, string? RepositoryId, string Path), ServerFile> Files { get; } = [];

    public List<RecordedRequest> Requests { get; } = [];

    /// <summary>When it returns a response, that response is used instead of the normal handling.</summary>
    public Func<RecordedRequest, HttpResponseMessage?>? Override { get; set; }

    public IEnumerable<RecordedRequest> Uploads => Requests.Where(r => r.Path == "files/versions");

    public IEnumerable<JsonObject> UploadedItems => Uploads.SelectMany(r => r.Json!["items"]!.AsArray()).Select(n => n!.AsObject());

    public string RepositoryId(string canonicalUrl) => _repositoryIds[canonicalUrl];

    public string CloneId(string localPath) => _cloneIds[localPath];

    /// <summary>Puts a file on the server as if another machine had sent it.</summary>
    public ServerFile Seed(string scope, string? repositoryId, string path, string text, int versionNo = 1)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var f = new ServerFile
        {
            SyncFileId = Guid.NewGuid().ToString(),
            VersionNo = versionNo,
            Hash = Core.SyncTargets.ContentNormalizer.HashHex(bytes),
            Text = text,
        };
        Files[(scope, repositoryId, path)] = f;
        return f;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        Assert.StartsWith(Prefix, path);
        path = path[Prefix.Length..];
        var recorded = new RecordedRequest(
            request.Method,
            path,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Device-Id", out var ids) ? ids.Single() : null,
            body);
        lock (_gate)
        {
            Requests.Add(recorded);
        }

        if (Override?.Invoke(recorded) is { } overridden)
        {
            return overridden;
        }

        Assert.NotNull(recorded.DeviceId);
        lock (_gate)
        {
            return (request.Method.Method, path) switch
            {
                ("PUT", "devices/me/clones") => Clones(recorded.Json!),
                ("POST", "files/versions") => Upload(recorded.Json!),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }
    }

    private HttpResponseMessage Clones(JsonNode json)
    {
        var result = new JsonArray();
        foreach (var c in json["clones"]!.AsArray())
        {
            var url = (string)c!["canonicalUrl"]!;
            var local = (string)c["localPath"]!;
            Assert.NotNull((string?)c["displayUrl"]);
            Assert.NotNull((string?)c["memoryFolderName"]);
            Assert.Contains((string)c["cloneKind"]!, new[] { "Clone", "Worktree" });
            if (!_repositoryIds.TryGetValue(url, out var repoId))
            {
                _repositoryIds[url] = repoId = Guid.NewGuid().ToString();
            }

            if (!_cloneIds.TryGetValue(local, out var cloneId))
            {
                _cloneIds[local] = cloneId = Guid.NewGuid().ToString();
            }

            result.Add(new JsonObject { ["localPath"] = local, ["repositoryId"] = repoId, ["deviceRepositoryId"] = cloneId });
        }

        return Json(new JsonObject { ["clones"] = result });
    }

    private HttpResponseMessage Upload(JsonNode json)
    {
        var items = json["items"]!.AsArray();
        Assert.InRange(items.Count, 1, 500);
        var results = new JsonArray();
        foreach (var node in items)
        {
            var item = node!.AsObject();
            var scope = (string)item["syncScope"]!;
            var repoId = (string?)item["repositoryId"];
            var devRepoId = (string?)item["deviceRepositoryId"];
            Assert.True(item.ContainsKey("repositoryId"));
            Assert.True(item.ContainsKey("deviceRepositoryId"));
            Assert.True(item.ContainsKey("content"));
            if (scope == "UserGlobal")
            {
                Assert.Null(repoId);
                Assert.Null(devRepoId);
            }
            else
            {
                Assert.NotNull(repoId);
                Assert.NotNull(devRepoId);
            }

            var tomb = (bool)item["isTombstone"]!;
            var content = item["content"];
            string? hash = null;
            string? text = null;
            if (tomb)
            {
                Assert.Null(content);
            }
            else
            {
                text = (string)content!["text"]!;
                hash = (string)content["contentHash"]!;
                var bytes = Encoding.UTF8.GetBytes(text);
                Assert.Equal(Core.SyncTargets.ContentNormalizer.HashHex(bytes), hash);
                Assert.Equal(bytes.Length, (long)content["contentSize"]!);
                Assert.True((bool)content["isText"]!);
                Assert.Null(content["binaryBase64"]);
            }

            var baseNo = (int)item["baseVersionNo"]!;
            var key = (scope, repoId, (string)item["relativePath"]!);
            var r = new JsonObject { ["clientRef"] = (string)item["clientRef"]! };
            if (!Files.TryGetValue(key, out var f))
            {
                Files[key] = f = new ServerFile { SyncFileId = Guid.NewGuid().ToString(), VersionNo = 0, IsTombstone = true };
            }

            r["syncFileId"] = f.SyncFileId;
            if (f.VersionNo > 0 && f.IsTombstone == tomb && f.Hash == hash)
            {
                r["outcome"] = "Identical";
            }
            else if (baseNo == f.VersionNo)
            {
                f.VersionNo++;
                f.Hash = hash;
                f.Text = text;
                f.IsTombstone = tomb;
                r["outcome"] = "Accepted";
                r["versionNo"] = f.VersionNo;
                r["changeSeq"] = 1;
            }
            else
            {
                var conflictId = Guid.NewGuid().ToString();
                f.Conflicts.Add(conflictId);
                r["outcome"] = "Conflict";
                r["versionNo"] = f.VersionNo + f.Conflicts.Count;
                r["conflictId"] = conflictId;
            }

            r["currentVersionNo"] = f.VersionNo;
            results.Add(r);
        }

        return Json(new JsonObject { ["results"] = results });
    }

    public static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Problem(HttpStatusCode status, string title) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { title, status = (int)status }), Encoding.UTF8, "application/problem+json"),
        };
}
