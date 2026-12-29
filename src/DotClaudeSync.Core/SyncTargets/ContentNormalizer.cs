using System.Security.Cryptography;
using System.Text;

namespace DotClaudeSync.Core.SyncTargets;

/// <summary>Line endings found in a text file (before normalizing).</summary>
public enum LineEnding
{
    /// <summary>No line break at all.</summary>
    None,

    Lf,

    Crlf,

    /// <summary>Lone CR (old Mac style). Kept as is when normalizing.</summary>
    Cr,

    /// <summary>More than one kind.</summary>
    Mixed,
}

/// <summary>A file's content in the form the server keeps.</summary>
/// <param name="IsText">UTF-8 text without NUL characters.</param>
/// <param name="HasBom">The original starts with a UTF-8 BOM.</param>
/// <param name="LineEnding">Line endings of the original.</param>
/// <param name="Bytes">Text: UTF-8, no BOM, CRLF turned into LF. Otherwise the raw bytes.</param>
/// <param name="Hash">Lower-case hex SHA-256 of <paramref name="Bytes"/>.</param>
public sealed record NormalizedContent(bool IsText, bool HasBom, LineEnding LineEnding, byte[] Bytes, string Hash);

/// <summary>
/// Puts content into the server's form (UTF-8, no BOM, LF) and hashes it, as the API says:
/// "テキストのファイルは UTF-8・改行は LF・BOM なしで送る。比べる・ハッシュを取るのも、この形にそろえたあと".
/// </summary>
public static class ContentNormalizer
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static NormalizedContent Normalize(ReadOnlySpan<byte> raw)
    {
        var hasBom = raw.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        var body = hasBom ? raw[3..] : raw;

        if (!IsUtf8Text(body))
        {
            var bytes = raw.ToArray();
            return new NormalizedContent(false, false, LineEnding.None, bytes, HashHex(bytes));
        }

        var lineEnding = Detect(body);
        var normalized = lineEnding is LineEnding.Crlf or LineEnding.Mixed ? CrlfToLf(body) : body.ToArray();
        return new NormalizedContent(true, hasBom, lineEnding, normalized, HashHex(normalized));
    }

    public static string HashHex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>UTF-8 that decodes strictly and has no NUL.</summary>
    public static bool IsUtf8Text(ReadOnlySpan<byte> body)
    {
        if (body.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        try
        {
            StrictUtf8.GetCharCount(body);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public static LineEnding Detect(ReadOnlySpan<byte> body)
    {
        bool lf = false, crlf = false, cr = false;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == (byte)'\r')
            {
                if (i + 1 < body.Length && body[i + 1] == (byte)'\n')
                {
                    crlf = true;
                    i++;
                }
                else
                {
                    cr = true;
                }
            }
            else if (body[i] == (byte)'\n')
            {
                lf = true;
            }
        }

        var kinds = (lf ? 1 : 0) + (crlf ? 1 : 0) + (cr ? 1 : 0);
        return kinds switch
        {
            0 => LineEnding.None,
            > 1 => LineEnding.Mixed,
            _ => lf ? LineEnding.Lf : crlf ? LineEnding.Crlf : LineEnding.Cr,
        };
    }

    private static byte[] CrlfToLf(ReadOnlySpan<byte> body)
    {
        var buffer = new byte[body.Length];
        var n = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == (byte)'\r' && i + 1 < body.Length && body[i + 1] == (byte)'\n')
            {
                continue;
            }

            buffer[n++] = body[i];
        }

        return buffer[..n];
    }
}
