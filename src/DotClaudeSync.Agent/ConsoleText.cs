using System.Text;

namespace DotClaudeSync.Agent;

/// <summary>Switches the console to UTF-8 and puts the previous encodings back on dispose.</summary>
internal sealed class ConsoleEncoding : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly Encoding? _previousOutput;
    private readonly Encoding? _previousInput;

    private ConsoleEncoding(Encoding? previousOutput, Encoding? previousInput)
    {
        _previousOutput = previousOutput;
        _previousInput = previousInput;
    }

    public static ConsoleEncoding UseUtf8()
    {
        // ReadKey (the password prompt) reads UTF-16 key events and is not affected by InputEncoding;
        // InputEncoding only decides how redirected stdin (--password-stdin) is decoded.
        var output = TrySet(() => Console.OutputEncoding, e => Console.OutputEncoding = e);
        var input = TrySet(() => Console.InputEncoding, e => Console.InputEncoding = e);
        return new ConsoleEncoding(output, input);
    }

    public void Dispose()
    {
        if (_previousOutput is not null)
        {
            TrySet(() => Console.OutputEncoding, e => Console.OutputEncoding = e, _previousOutput);
        }

        if (_previousInput is not null)
        {
            TrySet(() => Console.InputEncoding, e => Console.InputEncoding = e, _previousInput);
        }
    }

    /// <returns>The encoding before the change, or null when nothing was changed.</returns>
    private static Encoding? TrySet(Func<Encoding> get, Action<Encoding> set, Encoding? value = null)
    {
        try
        {
            var previous = get();
            var target = value ?? Utf8NoBom;
            if (previous.CodePage == target.CodePage && value is null)
            {
                // Already UTF-8 (e.g. Linux): still use the BOM-less instance, nothing to put back.
                set(target);
                return null;
            }

            set(target);
            return previous;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or ArgumentException)
        {
            // No console attached (service, redirected handles on some hosts): keep the defaults.
            return null;
        }
    }
}

/// <summary>Padding by display width, so that labels with full-width (CJK) characters line up.</summary>
internal static class DisplayWidth
{
    public static int Of(string s)
    {
        var width = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            width += IsWide(rune.Value) ? 2 : 1;
        }

        return width;
    }

    public static string PadRight(string s, int totalWidth)
    {
        var w = Of(s);
        return w >= totalWidth ? s : s + new string(' ', totalWidth - w);
    }

    // East Asian Wide / Fullwidth ranges that matter for Japanese text.
    private static bool IsWide(int c) =>
        c is >= 0x1100 and <= 0x115F
        or >= 0x2E80 and <= 0x303E
        or >= 0x3041 and <= 0x33FF
        or >= 0x3400 and <= 0x4DBF
        or >= 0x4E00 and <= 0x9FFF
        or >= 0xA000 and <= 0xA4CF
        or >= 0xAC00 and <= 0xD7A3
        or >= 0xF900 and <= 0xFAFF
        or >= 0xFE30 and <= 0xFE4F
        or >= 0xFF00 and <= 0xFF60
        or >= 0xFFE0 and <= 0xFFE6
        or >= 0x20000 and <= 0x3FFFD;
}
