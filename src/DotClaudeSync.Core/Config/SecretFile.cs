using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace DotClaudeSync.Core.Config;

/// <summary>
/// A small file only the current OS user can read. The OS-specific protection lives behind this
/// interface; callers only see plain bytes.
/// </summary>
public interface ISecretFile
{
    /// <summary>Full path of the file on disk.</summary>
    string Path { get; }

    /// <summary>Human-readable description of how the file is protected (for <c>status</c>).</summary>
    string Protection { get; }

    /// <summary>The plain content, or null when the file does not exist.</summary>
    byte[]? Read();

    /// <summary>Replaces the content atomically.</summary>
    void Write(ReadOnlySpan<byte> content);

    /// <summary>Deletes the file if it exists.</summary>
    void Delete();
}

public static class SecretFile
{
    /// <summary>Picks the protection for the current OS.</summary>
    /// <param name="configDir">Config folder (see <see cref="ConfigPaths"/>).</param>
    public static ISecretFile ForCurrentOs(string configDir)
    {
        if (OperatingSystem.IsWindows())
        {
            return new DpapiSecretFile(System.IO.Path.Combine(configDir, "tokens.dat"));
        }

        return new OwnerOnlySecretFile(System.IO.Path.Combine(configDir, "tokens.json"));
    }

    internal static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}

/// <summary>
/// Windows: the content is encrypted with DPAPI for the current user (<see cref="DataProtectionScope.CurrentUser"/>),
/// so only the same Windows account on the same machine can decrypt it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretFile(string path) : ISecretFile
{
    // Not a secret: it only keeps other programs that use DPAPI from decrypting this file by accident.
    private static readonly byte[] Entropy = "dotclaude-sync/tokens/v1"u8.ToArray();

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public string Protection => "DPAPI (current user)";

    public byte[]? Read()
    {
        if (!File.Exists(Path))
        {
            return null;
        }

        try
        {
            return ProtectedData.Unprotect(File.ReadAllBytes(Path), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException(
                $"The token file cannot be decrypted (made by another user or machine?): {Path}. Run `dotclaude-sync login` again.", ex);
        }
    }

    public void Write(ReadOnlySpan<byte> content)
    {
        ConfigPaths.EnsureDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var encrypted = ProtectedData.Protect(content.ToArray(), Entropy, DataProtectionScope.CurrentUser);
        AtomicFile.Write(Path, encrypted);
    }

    public void Delete() => SecretFile.DeleteIfExists(Path);
}

/// <summary>
/// Linux (and other Unix): a plain file created with mode 0600 inside a 0700 folder.
/// </summary>
/// <remarks>
/// The OS keyring (Secret Service / libsecret, or the kernel keyring) could be added later as another
/// <see cref="ISecretFile"/>; it is not used yet because headless machines often have no keyring daemon.
/// </remarks>
[UnsupportedOSPlatform("windows")]
public sealed class OwnerOnlySecretFile(string path) : ISecretFile
{
    public const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public string Protection => "file mode 0600";

    public byte[]? Read() => File.Exists(Path) ? File.ReadAllBytes(Path) : null;

    public void Write(ReadOnlySpan<byte> content)
    {
        ConfigPaths.EnsureDirectory(System.IO.Path.GetDirectoryName(Path)!);

        // The temporary file is created as 0600 and renamed over the old one, so the mode of the
        // result never depends on what was there before.
        AtomicFile.Write(Path, content, Mode);
    }

    public void Delete() => SecretFile.DeleteIfExists(Path);
}
