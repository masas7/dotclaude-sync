namespace DotClaudeSync.Core.Config;

/// <summary>Writes a file so that readers see either the old or the new content, never a torn one.</summary>
public static class AtomicFile
{
    /// <summary>
    /// Writes <paramref name="content"/> to a temporary file in the same folder, flushes it to disk and
    /// renames it over <paramref name="path"/>.
    /// </summary>
    /// <param name="unixCreateMode">
    /// Outside Windows, the mode the temporary file is created with (so it is never readable by others,
    /// not even for a moment). Ignored on Windows. Null uses the process default (umask).
    /// </param>
    public static void Write(string path, ReadOnlySpan<byte> content, UnixFileMode? unixCreateMode = null)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        var temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (unixCreateMode is { } mode && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = mode;
        }

        try
        {
            using (var fs = new FileStream(temp, options))
            {
                fs.Write(content);
                fs.Flush(flushToDisk: true);
            }

            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
