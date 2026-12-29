using System.Text;
using System.Text.Json;
using DotClaudeSync.Core.SyncTargets;

namespace DotClaudeSync.Core.Tests;

public class MemoryFolderNameTests
{
    [Theory]
    [InlineData(@"D:\x\y", "D--x-y")]
    [InlineData(@"C:\Users\u\src\my_repo.v2", "C--Users-u-src-my-repo-v2")]
    [InlineData(@"D:\日本語\repo", "D------repo")]
    [InlineData(@"D:\work space\a-b", "D--work-space-a-b")]
    [InlineData("/home/u/x", "-home-u-x")]
    [InlineData("/home/u/.config/repo", "-home-u--config-repo")]
    [InlineData("/srv/プロジェクト", "-srv-------")]
    public void Every_non_ascii_alphanumeric_becomes_a_dash(string path, string expected)
    {
        Assert.Equal(expected, MemoryFolderName.FromPath(path));
    }

    [Fact]
    public void A_surrogate_pair_becomes_two_dashes_as_in_javascript()
    {
        Assert.Equal("-home-u---", MemoryFolderName.FromPath("/home/u/\U0001F600"));
    }

    [Fact]
    public void Windows_matching_ignores_case_linux_does_not()
    {
        Assert.True(MemoryFolderName.Matches("d--Work-Repo", @"D:\work\repo", ignoreCase: true));
        Assert.False(MemoryFolderName.Matches("-home-u-Repo", "/home/u/repo", ignoreCase: false));
        Assert.True(MemoryFolderName.Matches("-home-u-repo", "/home/u/repo", ignoreCase: false));
    }

    [Fact]
    public void Long_names_match_by_the_first_200_characters_and_a_hash_suffix()
    {
        var path = "/home/u/" + new string('a', 250);
        var derived = MemoryFolderName.FromPath(path);
        Assert.True(MemoryFolderName.Matches(derived[..200] + "-1x2y3z", path, false));
        Assert.False(MemoryFolderName.Matches(derived, path, false));
        Assert.False(MemoryFolderName.Matches(derived[..199] + "b-1x2y3z", path, false));
    }
}

public class ContentNormalizerTests
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Hash_is_sha256_of_utf8_lf_without_bom()
    {
        // sha256("a\n")
        Assert.Equal("87428fc522803d31065e7bce3cf03fe475096631e5e07bbd7a0fde60c4cf25c7",
            ContentNormalizer.Normalize(Utf8("a\n")).Hash);
    }

    [Fact]
    public void Crlf_and_bom_do_not_change_the_hash()
    {
        var lf = ContentNormalizer.Normalize(Utf8("one\ntwo\n"));
        var crlf = ContentNormalizer.Normalize(Utf8("one\r\ntwo\r\n"));
        var bomCrlf = ContentNormalizer.Normalize([0xEF, 0xBB, 0xBF, .. Utf8("one\r\ntwo\r\n")]);

        Assert.Equal(lf.Hash, crlf.Hash);
        Assert.Equal(lf.Hash, bomCrlf.Hash);
        Assert.Equal(Utf8("one\ntwo\n"), bomCrlf.Bytes);

        Assert.Equal(LineEnding.Lf, lf.LineEnding);
        Assert.False(lf.HasBom);
        Assert.Equal(LineEnding.Crlf, crlf.LineEnding);
        Assert.True(bomCrlf.HasBom);
        Assert.Equal(LineEnding.Crlf, bomCrlf.LineEnding);
    }

    [Fact]
    public void Mixed_line_endings_are_reported_and_crlf_is_folded()
    {
        var n = ContentNormalizer.Normalize(Utf8("a\r\nb\nc"));
        Assert.Equal(LineEnding.Mixed, n.LineEnding);
        Assert.Equal(Utf8("a\nb\nc"), n.Bytes);
    }

    [Fact]
    public void Lone_cr_is_reported_and_kept()
    {
        var n = ContentNormalizer.Normalize(Utf8("a\rb"));
        Assert.Equal(LineEnding.Cr, n.LineEnding);
        Assert.Equal(Utf8("a\rb"), n.Bytes);
    }

    [Fact]
    public void No_line_break_is_none()
    {
        Assert.Equal(LineEnding.None, ContentNormalizer.Normalize(Utf8("日本語")).LineEnding);
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0x00, 0x62 })]
    [InlineData(new byte[] { 0xFF, 0xFE, 0x61, 0x00 })]
    [InlineData(new byte[] { 0x61, 0xC3 })]
    public void Nul_or_invalid_utf8_is_not_text_and_hashed_raw(byte[] raw)
    {
        var n = ContentNormalizer.Normalize(raw);
        Assert.False(n.IsText);
        Assert.Equal(raw, n.Bytes);
        Assert.Equal(ContentNormalizer.HashHex(raw), n.Hash);
    }
}

public class SettingsJsonFilterTests
{
    private static string Strip(string json, out IReadOnlyList<string> removed) =>
        Encoding.UTF8.GetString(SettingsJsonFilter.RemoveTopLevelKeys(Encoding.UTF8.GetBytes(json), SettingsJsonFilter.MachineSpecificKeys, out removed));

    [Fact]
    public void Removes_hooks_and_statusLine_and_keeps_the_rest_byte_for_byte()
    {
        var json = "{\n  \"theme\": \"dark\",\n  \"hooks\": { \"Stop\": [ { \"command\": \"C:/x.cmd\" } ] },\n  \"zeta\":1,\n  \"statusLine\": {\"type\":\"command\"},\n  \"alpha\": [1, 2]\n}\n";

        var result = Strip(json, out var removed);

        Assert.Equal("{\n  \"theme\": \"dark\",\n  \"zeta\":1,\n  \"alpha\": [1, 2]\n}\n", result);
        Assert.Equal(["hooks", "statusLine"], removed);
    }

    [Fact]
    public void Removes_a_first_and_a_last_key()
    {
        Assert.Equal("{\"a\":1}", Strip("{\"hooks\":{},\"a\":1,\"statusLine\":\"x\"}", out _));
    }

    [Fact]
    public void Removes_the_only_key()
    {
        Assert.Equal("{  }", Strip("{ \"hooks\": {\"a\": [1]} }", out var removed));
        Assert.Single(removed);
    }

    [Fact]
    public void Nested_keys_with_the_same_name_are_kept()
    {
        var json = "{\"env\":{\"hooks\":1,\"statusLine\":2}}";
        Assert.Equal(json, Strip(json, out var removed));
        Assert.Empty(removed);
    }

    [Fact]
    public void Result_is_still_valid_json()
    {
        var result = Strip("{\"statusLine\":1, \"a\": {\"b\": \"}\"}, \"hooks\": [\"{\"]}", out _);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal("}", doc.RootElement.GetProperty("a").GetProperty("b").GetString());
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("{\"a\":")]
    [InlineData("{} {}")]
    public void Not_an_object_throws(string json)
    {
        Assert.ThrowsAny<JsonException>(() => Strip(json, out _));
    }
}
