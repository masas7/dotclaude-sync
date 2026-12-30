using System.Text;
using System.Text.Json;

namespace DotClaudeSync.Core.SyncTargets;

/// <summary>A file's content in the server's form, ready to send.</summary>
/// <param name="Text">UTF-8, no BOM, LF (<c>settings.json</c> without the machine-specific keys).</param>
/// <param name="Size">Byte count of <paramref name="Text"/> in UTF-8 (the API's <c>contentSize</c>).</param>
/// <param name="Hash">Lower-case hex SHA-256 of those bytes (the API's <c>contentHash</c>).</param>
public sealed record UploadContent(string Text, long Size, string Hash);

/// <summary>Reads a listed file again, just before sending it, in exactly the form the collector hashed.</summary>
public static class SyncContentReader
{
    /// <summary>Whether the file is <c>~/.claude/settings.json</c> (sent without <see cref="SettingsJsonFilter.MachineSpecificKeys"/>).</summary>
    public static bool IsUserSettings(SyncTargetFile file) =>
        file.Scope == SyncScope.UserGlobal && file.RelativePath.Equals("settings.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads and normalizes <paramref name="file"/>. Returns null with a reason when it can no longer be sent
    /// (gone, locked, grown too large, no longer text, broken JSON).
    /// </summary>
    public static UploadContent? Read(SyncTargetFile file, long maxBytes, out SkipReason reason)
    {
        if (ClaudeDirectory.IsNeverRead(file.FullPath))
        {
            throw new InvalidOperationException("Refusing to read a credentials / account file.");
        }

        reason = SkipReason.None;
        byte[] raw;
        try
        {
            using var fs = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > maxBytes)
            {
                reason = SkipReason.TooLarge;
                return null;
            }

            raw = new byte[fs.Length];
            fs.ReadExactly(raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = SkipReason.Unreadable;
            return null;
        }

        var n = ContentNormalizer.Normalize(raw);
        if (!n.IsText)
        {
            reason = SkipReason.NotText;
            return null;
        }

        var bytes = n.Bytes;
        if (IsUserSettings(file))
        {
            try
            {
                bytes = SettingsJsonFilter.RemoveTopLevelKeys(bytes, SettingsJsonFilter.MachineSpecificKeys, out _);
            }
            catch (JsonException)
            {
                reason = SkipReason.InvalidJson;
                return null;
            }
        }

        var hash = ReferenceEquals(bytes, n.Bytes) ? n.Hash : ContentNormalizer.HashHex(bytes);
        return new UploadContent(Encoding.UTF8.GetString(bytes), bytes.Length, hash);
    }
}
