using System.Net;
using System.Text;

namespace DotClaudeSync.Core.Api;

/// <summary>The server answered with an error status. <see cref="Problem"/> holds the RFC 7807 body when there was one.</summary>
public class ApiProblemException : Exception
{
    public ApiProblemException(HttpStatusCode statusCode, Problem? problem, TimeSpan? retryAfter = null, string? rawBody = null)
        : base(BuildMessage(statusCode, problem, rawBody))
    {
        StatusCode = statusCode;
        Problem = problem;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode StatusCode { get; }

    public Problem? Problem { get; }

    /// <summary>From the <c>Retry-After</c> header (mostly with 429).</summary>
    public TimeSpan? RetryAfter { get; }

    private static string BuildMessage(HttpStatusCode status, Problem? problem, string? rawBody)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP {(int)status} {problem?.Title ?? status.ToString()}");
        if (!string.IsNullOrWhiteSpace(problem?.Detail))
        {
            sb.Append($": {problem.Detail}");
        }
        else if (problem is null && !string.IsNullOrWhiteSpace(rawBody))
        {
            sb.Append($": {rawBody}");
        }

        if (problem?.Errors is { Count: > 0 } errors)
        {
            foreach (var (field, messages) in errors)
            {
                sb.Append($"{Environment.NewLine}  {field}: {string.Join(" ", messages)}");
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// There is no usable login session (never logged in, logged out, or the server rejected the refresh token).
/// The saved tokens have been cleared; the user has to run <c>dotclaude-sync login</c>.
/// </summary>
public sealed class LoginRequiredException(string reason, Exception? inner = null)
    : Exception($"{reason} Please run `dotclaude-sync login`.", inner);
