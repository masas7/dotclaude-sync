using System.Text.Json;

namespace DotClaudeSync.Core.SyncTargets;

/// <summary>
/// Removes top-level keys from a JSON object without re-formatting the rest:
/// key order, spacing and comments of the kept part stay byte for byte as they were.
/// </summary>
public static class SettingsJsonFilter
{
    /// <summary>Keys of <c>~/.claude/settings.json</c> that are machine specific and not sent (spec 1.2).</summary>
    public static readonly IReadOnlyList<string> MachineSpecificKeys = ["hooks", "statusLine"];

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Returns <paramref name="utf8Json"/> without the given top-level keys (every occurrence).
    /// </summary>
    /// <exception cref="JsonException">The input is not a JSON object.</exception>
    public static byte[] RemoveTopLevelKeys(ReadOnlySpan<byte> utf8Json, IReadOnlyCollection<string> keys, out IReadOnlyList<string> removed)
    {
        var found = new List<string>();
        var buffer = utf8Json.ToArray();
        while (true)
        {
            var props = ReadTopLevel(buffer);
            var k = props.FindIndex(p => keys.Contains(p.Name));
            if (k < 0)
            {
                removed = found;
                return buffer;
            }

            found.Add(props[k].Name);

            // Remove the separator together with the property so that the rest stays valid JSON:
            // not first -> from the end of the previous value (takes the comma before it);
            // first of several -> up to the start of the next name (takes the comma after it).
            var (from, to) = k > 0
                ? (props[k - 1].End, props[k].End)
                : props.Count > 1 ? (props[k].Start, props[k + 1].Start) : (props[k].Start, props[k].End);
            buffer = [.. buffer.AsSpan(0, from), .. buffer.AsSpan(to)];
        }
    }

    private static List<Property> ReadTopLevel(byte[] buffer)
    {
        var reader = new Utf8JsonReader(buffer, ReaderOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("not a JSON object");
        }

        var props = new List<Property>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var start = checked((int)reader.TokenStartIndex);
            var name = reader.GetString()!;
            reader.Read();
            reader.Skip();
            props.Add(new Property(name, start, checked((int)reader.BytesConsumed)));
        }

        if (reader.TokenType != JsonTokenType.EndObject)
        {
            throw new JsonException("unterminated JSON object");
        }

        if (reader.Read())
        {
            throw new JsonException("data after the JSON object");
        }

        return props;
    }

    private readonly record struct Property(string Name, int Start, int End);
}
