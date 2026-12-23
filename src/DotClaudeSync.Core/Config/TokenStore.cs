using System.Text.Json;
using DotClaudeSync.Core.Api;

namespace DotClaudeSync.Core.Config;

/// <summary>The login session as saved on disk. Never print or log the token values.</summary>
public sealed record StoredTokens(
    string SessionId,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt)
{
    /// <summary>Builds the saved form from a token response received at <paramref name="receivedAt"/>.</summary>
    public static StoredTokens From(TokenResponse response, DateTimeOffset receivedAt) => new(
        response.SessionId,
        response.RefreshToken,
        receivedAt.AddSeconds(response.RefreshTokenExpiresInSeconds),
        response.AccessToken,
        receivedAt.AddSeconds(response.ExpiresInSeconds));

    // Keep the tokens out of debugger views, logs and exception messages.
    public override string ToString() =>
        $"StoredTokens {{ AccessTokenExpiresAt = {AccessTokenExpiresAt:O}, RefreshTokenExpiresAt = {RefreshTokenExpiresAt:O} }}";
}

/// <summary>Where the API client keeps the login session.</summary>
public interface ITokenStore
{
    StoredTokens? Load();

    void Save(StoredTokens tokens);

    void Clear();
}

/// <summary>Keeps the session as JSON in an <see cref="ISecretFile"/>.</summary>
public sealed class SecretFileTokenStore(ISecretFile file) : ITokenStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ISecretFile File { get; } = file;

    public StoredTokens? Load()
    {
        var bytes = File.Read();
        if (bytes is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredTokens>(bytes, JsonOptions);
        }
        catch (JsonException ex)
        {
            // Do not include the content: it holds tokens.
            throw new InvalidDataException($"The token file is broken: {File.Path}. Run `dotclaude-sync login` again.", ex);
        }
    }

    public void Save(StoredTokens tokens) => File.Write(JsonSerializer.SerializeToUtf8Bytes(tokens, JsonOptions));

    public void Clear() => File.Delete();
}

/// <summary>An in-memory store (tests, or one-shot use).</summary>
public sealed class InMemoryTokenStore(StoredTokens? initial = null) : ITokenStore
{
    private readonly Lock _gate = new();
    private StoredTokens? _tokens = initial;

    public int SaveCount { get; private set; }

    public StoredTokens? Load()
    {
        lock (_gate)
        {
            return _tokens;
        }
    }

    public void Save(StoredTokens tokens)
    {
        lock (_gate)
        {
            _tokens = tokens;
            SaveCount++;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _tokens = null;
        }
    }
}
