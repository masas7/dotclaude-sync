using System.Globalization;
using System.Net;
using DotClaudeSync.Core.Api;
using DotClaudeSync.Core.Config;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Core.Push;

public sealed class PushOptions
{
    /// <summary>Only plan: nothing is sent (not even the clone report) and the state is not written.</summary>
    public bool DryRun { get; init; }

    /// <summary>Items per API-SYNC02 request (the API's <c>maxItems</c>).</summary>
    public int MaxItemsPerRequest { get; init; } = UploadRequest.MaxItems;

    /// <summary>
    /// Sum of <c>contentSize</c> per API-SYNC02 request. The API does not state the server's limit yet;
    /// a file bigger than this goes alone.
    /// </summary>
    public long MaxContentBytesPerRequest { get; init; } = 4L * 1024 * 1024;

    public long MaxFileBytes { get; init; } = SyncTargetLimits.MaxFileBytes;

    /// <summary>Compare local paths case-insensitively (Windows).</summary>
    public bool IgnoreCase { get; init; } = OperatingSystem.IsWindows();

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>One file the server answered <c>Conflict</c> for.</summary>
public sealed record PushConflict(PlannedUpload Upload, string? ConflictId);

public sealed class PushResult
{
    public required PushPlan Plan { get; init; }

    public bool DryRun { get; init; }

    /// <summary>Working folders sent with API-REPO01 (or that would be).</summary>
    public int ClonesReported { get; init; }

    public Dictionary<UploadKind, int> Accepted { get; } = [];

    public int Identical { get; set; }

    public List<PushConflict> Conflicts { get; } = [];

    /// <summary>Items the server returned no result for (sent again next time).</summary>
    public int MissingResults { get; set; }

    /// <summary>Planned, but could not be read just before sending, or rejected as too large.</summary>
    public Dictionary<PushSkipKind, int> SkippedAtSend { get; } = [];

    /// <summary>Planned as changed, but back to the known content when read again.</summary>
    public int UnchangedAtSend { get; set; }

    public int Requests { get; set; }

    public long BytesSent { get; set; }

    public int AcceptedTotal => Accepted.Values.Sum();
}

/// <summary>
/// <c>push</c>: reports the clones (API-REPO01), sends the files that changed since the last push in batches
/// (API-SYNC02) and keeps <c>state.json</c> up to date after every batch.
/// </summary>
public sealed class PushRunner(DotClaudeSyncApiClient? client, SyncStateStore store, PushOptions options)
{
    /// <param name="serverUrl">The server the state belongs to (settings).</param>
    /// <param name="deviceId">This machine's ID (settings).</param>
    public async Task<PushResult> RunAsync(
        SyncTargetReport report,
        string? serverUrl,
        string? deviceId,
        SyncChoices? choices,
        CancellationToken ct = default)
    {
        var loaded = store.Load();
        var state = loaded.BelongsTo(serverUrl, deviceId) ? loaded : new SyncState { ServerUrl = serverUrl, DeviceId = deviceId };
        var comparer = options.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var cloneItems = PushPlanner.ClonesToReport(report, choices, options.IgnoreCase);

        List<CloneMapping> mappings;
        if (options.DryRun)
        {
            mappings = state.Clones;
        }
        else
        {
            var api = client ?? throw new InvalidOperationException("push needs an API client unless it is a dry run.");
            var reported = await api.ReportClonesAsync(new ClonesReport(cloneItems), ct).ConfigureAwait(false);
            var byPath = cloneItems.ToDictionary(c => c.LocalPath, comparer);
            mappings = [];
            foreach (var r in reported.Clones)
            {
                if (byPath.TryGetValue(r.LocalPath, out var sent))
                {
                    mappings.Add(new CloneMapping(sent.LocalPath, sent.CanonicalUrl, r.RepositoryId, r.DeviceRepositoryId));
                }
            }

            state = state with { Clones = mappings };
            store.Save(state);
        }

        var lookup = new Dictionary<string, CloneMapping>(comparer);
        foreach (var m in mappings)
        {
            lookup[m.LocalPath] = m;
        }

        var plan = PushPlanner.Plan(report, p => lookup.GetValueOrDefault(p), state.Files, choices, options.IgnoreCase, allowUnmapped: options.DryRun);
        var result = new PushResult { Plan = plan, DryRun = options.DryRun, ClonesReported = cloneItems.Count };
        if (options.DryRun || plan.Uploads.Count == 0)
        {
            return result;
        }

        var files = new Dictionary<FileKey, FileSyncState>();
        foreach (var e in state.Files)
        {
            files[e.Key] = e;
        }

        var batch = new List<(PlannedUpload Upload, UploadItem Item)>();
        long batchBytes = 0;
        var refNo = 0;
        foreach (var u in plan.Uploads)
        {
            ct.ThrowIfCancellationRequested();
            FileContent? content = null;
            if (u.Kind != UploadKind.Deleted)
            {
                var read = SyncContentReader.Read(u.File!, options.MaxFileBytes, out var why);
                if (read is null)
                {
                    Count(result.SkippedAtSend, PushPlanner.SkipKindOf(why));
                    continue;
                }

                if (u.Previous is { IsTombstone: false } p && p.ContentHash == read.Hash)
                {
                    result.UnchangedAtSend++;
                    continue;
                }

                content = new FileContent(read.Hash, read.Size, IsText: true, Text: read.Text);
            }

            var size = content?.ContentSize ?? 0;
            if (batch.Count > 0 && (batch.Count >= options.MaxItemsPerRequest || batchBytes + size > options.MaxContentBytesPerRequest))
            {
                await SendAsync(batch, files, result, ct).ConfigureAwait(false);
                SaveState(ref state, files);
                batch.Clear();
                batchBytes = 0;
            }

            var item = new UploadItem(
                (++refNo).ToString(CultureInfo.InvariantCulture),
                ToApi(u.Key.Scope),
                u.Key.RepositoryId,
                u.Key.RelativePath,
                u.Key.DeviceRepositoryId,
                u.BaseVersionNo,
                IsTombstone: u.Kind == UploadKind.Deleted,
                content);
            batch.Add((u, item));
            batchBytes += size;
        }

        if (batch.Count > 0)
        {
            await SendAsync(batch, files, result, ct).ConfigureAwait(false);
            SaveState(ref state, files);
        }

        return result;
    }

    private void SaveState(ref SyncState state, Dictionary<FileKey, FileSyncState> files)
    {
        state = state with
        {
            Files = files.Values
                .OrderBy(f => f.Scope)
                .ThenBy(f => f.RepositoryId, StringComparer.Ordinal)
                .ThenBy(f => f.DeviceRepositoryId, StringComparer.Ordinal)
                .ThenBy(f => f.RelativePath, StringComparer.Ordinal)
                .ToList(),
        };
        store.Save(state);
    }

    /// <summary>Sends one batch; on 413 splits it in two and tries again.</summary>
    private async Task SendAsync(
        List<(PlannedUpload Upload, UploadItem Item)> batch,
        Dictionary<FileKey, FileSyncState> files,
        PushResult result,
        CancellationToken ct)
    {
        UploadResponse response;
        try
        {
            result.Requests++;
            response = await client!.UploadVersionsAsync(new UploadRequest(batch.Select(b => b.Item).ToList()), ct).ConfigureAwait(false);
        }
        catch (ApiProblemException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            if (batch.Count == 1)
            {
                Count(result.SkippedAtSend, PushSkipKind.RejectedAsTooLarge);
                return;
            }

            var half = batch.Count / 2;
            await SendAsync(batch[..half], files, result, ct).ConfigureAwait(false);
            await SendAsync(batch[half..], files, result, ct).ConfigureAwait(false);
            return;
        }

        result.BytesSent += batch.Sum(b => b.Item.Content?.ContentSize ?? 0);
        var byRef = new Dictionary<string, UploadResult>(StringComparer.Ordinal);
        foreach (var r in response.Results ?? [])
        {
            if (r?.ClientRef is not null)
            {
                byRef.TryAdd(r.ClientRef, r);
            }
        }

        var now = options.Time.GetUtcNow();
        foreach (var (u, item) in batch)
        {
            if (!byRef.TryGetValue(item.ClientRef, out var r) || string.IsNullOrEmpty(r.SyncFileId))
            {
                result.MissingResults++;
                continue;
            }

            if (r.Outcome == UploadOutcome.Identical && Guid.TryParse(r.SyncFileId, out var id) && id == Guid.Empty)
            {
                // The all-zero ID means the server does not have the file (a deletion of a file it never had):
                // there is nothing to keep in the local state.
                files.Remove(u.Key);
                result.Identical++;
                continue;
            }

            var prev = u.Previous;
            var next = new FileSyncState
            {
                Scope = u.Key.Scope,
                RepositoryId = u.Key.RepositoryId,
                DeviceRepositoryId = u.Key.DeviceRepositoryId,
                RelativePath = u.Key.RelativePath,
                CanonicalUrl = u.CanonicalUrl,
                SyncFileId = r.SyncFileId,
                ContentHash = item.Content?.ContentHash,
                IsTombstone = item.IsTombstone,
                UpdatedAt = now,
            };

            switch (r.Outcome)
            {
                case UploadOutcome.Accepted:
                    next = next with { VersionNo = r.VersionNo ?? r.CurrentVersionNo };
                    Count(result.Accepted, u.Kind);
                    break;
                case UploadOutcome.Identical:
                    next = next with { VersionNo = r.CurrentVersionNo };
                    result.Identical++;
                    break;
                default:
                    // The version is not advanced: the content stays a candidate of the conflict on the server.
                    // The hash is kept so that the same content is not sent again on every push.
                    next = next with { VersionNo = prev?.VersionNo ?? u.BaseVersionNo, ConflictId = r.ConflictId };
                    result.Conflicts.Add(new PushConflict(u, r.ConflictId));
                    break;
            }

            files[u.Key] = next;
        }
    }

    private static ApiSyncScope ToApi(SyncScope s) => s switch
    {
        SyncScope.UserGlobal => ApiSyncScope.UserGlobal,
        SyncScope.ProjectMemory => ApiSyncScope.ProjectMemory,
        _ => ApiSyncScope.ProjectLocal,
    };

    private static void Count<T>(Dictionary<T, int> d, T key)
        where T : notnull => d[key] = d.GetValueOrDefault(key) + 1;
}
