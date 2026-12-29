using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DotClaudeSync.Core.SyncTargets;

/// <summary>Result of asking git which files it tracks.</summary>
/// <param name="Tracked">Relative paths (with <c>/</c>) that git tracks, or null when it could not be told.</param>
/// <param name="Error">Why it could not be told.</param>
public sealed record TrackedCheckResult(IReadOnlySet<string>? Tracked, string? Error);

/// <summary>Tells which files of a working folder are tracked by git (spec 0.3: only untracked files are synced).</summary>
public interface ITrackedFileChecker
{
    TrackedCheckResult Check(string workDir, IReadOnlyList<string> relativePaths);
}

/// <summary>
/// Runs <c>git ls-files --cached</c>. Read-only: optional locks are off (no index refresh is written)
/// and <c>core.fsmonitor</c> is disabled so that a repository's config cannot start a program.
/// </summary>
public sealed class GitTrackedFileChecker : ITrackedFileChecker
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private string? _gitMissing;

    public TrackedCheckResult Check(string workDir, IReadOnlyList<string> relativePaths)
    {
        if (relativePaths.Count == 0)
        {
            return new TrackedCheckResult(new HashSet<string>(), null);
        }

        if (_gitMissing is not null)
        {
            return new TrackedCheckResult(null, _gitMissing);
        }

        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "--literal-pathspecs", "-C", workDir, "ls-files", "-z", "--cached", "--" })
        {
            psi.ArgumentList.Add(a);
        }

        foreach (var p in relativePaths)
        {
            psi.ArgumentList.Add(p);
        }

        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

        try
        {
            using var proc = Process.Start(psi)!;
            proc.StandardInput.Close();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(Timeout))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return new TrackedCheckResult(null, "git timed out");
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                var first = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                return new TrackedCheckResult(null, $"git exited with {proc.ExitCode}: {first}");
            }

            var tracked = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            return new TrackedCheckResult(tracked, null);
        }
        catch (Win32Exception)
        {
            _gitMissing = "git not found";
            return new TrackedCheckResult(null, _gitMissing);
        }
    }
}
