using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotClaudeSync.Core.Config;

/// <summary>Plain (non-secret) settings.</summary>
/// <param name="ServerUrl">API base URL, as in the <c>servers</c> of the API definition (e.g. <c>https://sync.example.com/api/v1</c>).</param>
/// <param name="DeviceId">This machine's ID from API-DEV04, once registered.</param>
/// <param name="Choices">What the user chose on the first run. Null = nothing chosen yet.</param>
public sealed record AgentSettings(string? ServerUrl = null, string? DeviceId = null, SyncChoices? Choices = null);

/// <summary>
/// The user's answers for the files that are "chosen on the first run" (spec 4, 5.3). There is no screen to
/// choose yet, so this stays empty; until a file is chosen it is not sent.
/// </summary>
/// <param name="UserFiles">
/// Files directly under <c>~/.claude</c> added by the user (e.g. <c>review.md</c>), by relative path:
/// true = sync, false = do not sync.
/// </param>
/// <param name="Clones">Nested / tool-made working folders, by local path: true = sync, false = do not sync.</param>
/// <param name="MemoryFolders">
/// Memory folders made by opening Claude Code in a subfolder of a clone (<c>projects/&lt;name&gt;</c>): the
/// canonical URL of the repository they belong to, or null = do not sync. Kept but not used yet.
/// </param>
public sealed record SyncChoices(
    IReadOnlyDictionary<string, bool>? UserFiles = null,
    IReadOnlyDictionary<string, bool>? Clones = null,
    IReadOnlyDictionary<string, string?>? MemoryFolders = null);

/// <summary>Reads and writes <c>settings.json</c> in the config folder.</summary>
public sealed class SettingsStore(string configDir)
{
    public const string FileName = "settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Path { get; } = System.IO.Path.Combine(configDir, FileName);

    /// <summary>Loads the settings; an absent file gives empty settings.</summary>
    public AgentSettings Load()
    {
        if (!File.Exists(Path))
        {
            return new AgentSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<AgentSettings>(File.ReadAllBytes(Path), JsonOptions) ?? new AgentSettings();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"設定ファイルが壊れています: {Path}（{ex.Message}）", ex);
        }
    }

    public void Save(AgentSettings settings)
    {
        ConfigPaths.EnsureDirectory(System.IO.Path.GetDirectoryName(Path)!);
        AtomicFile.Write(Path, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));
    }
}
