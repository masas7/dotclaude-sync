using System.Text.Json;
using System.Text.Json.Serialization;
using DotClaudeSync.Core.Config;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Core.Push;

/// <summary>Which file of the server a local file is: (scope, repository, clone, relative path).</summary>
/// <param name="RepositoryId">Null for <see cref="SyncScope.UserGlobal"/>.</param>
/// <param name="DeviceRepositoryId">The clone (API-REPO01). Null for <see cref="SyncScope.UserGlobal"/>.</param>
public readonly record struct FileKey(SyncScope Scope, string? RepositoryId, string? DeviceRepositoryId, string RelativePath);

/// <summary>What this machine knows about one synced file.</summary>
public sealed record FileSyncState
{
    public required SyncScope Scope { get; init; }

    public string? RepositoryId { get; init; }

    public string? DeviceRepositoryId { get; init; }

    public required string RelativePath { get; init; }

    /// <summary>For messages only.</summary>
    public string? CanonicalUrl { get; init; }

    public required string SyncFileId { get; init; }

    /// <summary>The version this machine's copy is based on (sent as <c>baseVersionNo</c> next time).</summary>
    public int VersionNo { get; init; }

    /// <summary>Hash of the content last sent (or received), in the server's form.</summary>
    public string? ContentHash { get; init; }

    /// <summary>The last thing sent was a deletion.</summary>
    public bool IsTombstone { get; init; }

    /// <summary>Set when the last send ended in a conflict; cleared by the next Accepted / Identical.</summary>
    public string? ConflictId { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    [JsonIgnore]
    public FileKey Key => new(Scope, RepositoryId, DeviceRepositoryId, RelativePath);
}

/// <summary>A clone as the server registered it (API-REPO01), remembered so that <c>push --dry-run</c> can work offline.</summary>
public sealed record CloneMapping(string LocalPath, string CanonicalUrl, string RepositoryId, string DeviceRepositoryId);

/// <summary>The local sync state (<c>state.json</c> in the config folder).</summary>
public sealed record SyncState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>The state only means something for this server and device; otherwise it is ignored.</summary>
    public string? ServerUrl { get; init; }

    public string? DeviceId { get; init; }

    public List<CloneMapping> Clones { get; init; } = [];

    public List<FileSyncState> Files { get; init; } = [];

    public bool BelongsTo(string? serverUrl, string? deviceId) =>
        string.Equals(ServerUrl, serverUrl, StringComparison.Ordinal) && string.Equals(DeviceId, deviceId, StringComparison.Ordinal);
}

/// <summary>Reads and writes <c>state.json</c>. Writes go to a temporary file that then replaces the old one.</summary>
public sealed class SyncStateStore(string configDir)
{
    public const string FileName = "state.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Path { get; } = System.IO.Path.Combine(configDir, FileName);

    /// <summary>Loads the state; an absent file gives an empty one.</summary>
    /// <exception cref="InvalidDataException">The file is broken or from a newer agent.</exception>
    public SyncState Load()
    {
        if (!File.Exists(Path))
        {
            return new SyncState();
        }

        SyncState? state;
        try
        {
            state = JsonSerializer.Deserialize<SyncState>(File.ReadAllBytes(Path), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"同期の状態のファイルが壊れています: {Path}（{ex.Message}）", ex);
        }

        if (state is null)
        {
            return new SyncState();
        }

        if (state.SchemaVersion > SyncState.CurrentSchemaVersion)
        {
            throw new InvalidDataException($"同期の状態のファイルが、このエージェントより新しい形式です: {Path}");
        }

        return state;
    }

    public void Save(SyncState state)
    {
        ConfigPaths.EnsureDirectory(System.IO.Path.GetDirectoryName(Path)!);
        AtomicFile.Write(Path, JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions));
    }
}
