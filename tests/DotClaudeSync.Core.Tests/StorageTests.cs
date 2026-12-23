using System.Runtime.Versioning;
using System.Text;
using DotClaudeSync.Core.Config;

namespace DotClaudeSync.Core.Tests;

public class StorageTests
{
    private static readonly StoredTokens Sample = new(
        "session-example",
        "refresh-token-example-0123456789",
        new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
        "access-token-example-0123456789",
        new DateTimeOffset(2026, 1, 1, 0, 15, 0, TimeSpan.Zero));

    // ---- settings ----------------------------------------------------------------------------

    [Fact]
    public void Settings_missing_file_gives_empty_settings()
    {
        using var t = new TempTree();
        Assert.Equal(new AgentSettings(), new SettingsStore(Path.Combine(t.Root, "config")).Load());
    }

    [Fact]
    public void Settings_round_trip_as_camel_case_json()
    {
        using var t = new TempTree();
        var dir = Path.Combine(t.Root, "config");
        var store = new SettingsStore(dir);
        var settings = new AgentSettings("https://sync.example.com/api/v1/", "3f1c1f0e-0000-4000-8000-000000000001");

        store.Save(settings);

        Assert.Equal(settings, new SettingsStore(dir).Load());
        var json = File.ReadAllText(store.Path);
        Assert.Contains("\"serverUrl\"", json);
        Assert.Contains("\"deviceId\"", json);
    }

    [Fact]
    public void Broken_settings_file_is_reported()
    {
        using var t = new TempTree();
        var path = t.File(Path.Combine("config", SettingsStore.FileName), "{ not json");

        var ex = Assert.Throws<InvalidDataException>(() => new SettingsStore(Path.GetDirectoryName(path)!).Load());
        Assert.Contains(SettingsStore.FileName, ex.Message);
    }

    // ---- tokens ------------------------------------------------------------------------------

    [Fact]
    public void Tokens_round_trip_and_clear()
    {
        using var t = new TempTree();
        var dir = Path.Combine(t.Root, "config");
        var store = new SecretFileTokenStore(SecretFile.ForCurrentOs(dir));

        Assert.Null(store.Load());
        store.Save(Sample);
        Assert.Equal(Sample, new SecretFileTokenStore(SecretFile.ForCurrentOs(dir)).Load());

        var rotated = Sample with { RefreshToken = "refresh-token-example-rotated", AccessToken = "access-token-example-rotated" };
        store.Save(rotated);
        Assert.Equal(rotated, store.Load());

        store.Clear();
        Assert.Null(store.Load());
        Assert.False(File.Exists(store.File.Path));
        store.Clear();
    }

    [Fact]
    public void Writes_leave_no_temporary_files()
    {
        using var t = new TempTree();
        var dir = Path.Combine(t.Root, "config");
        var tokens = new SecretFileTokenStore(SecretFile.ForCurrentOs(dir));
        var settings = new SettingsStore(dir);

        for (var i = 0; i < 3; i++)
        {
            tokens.Save(Sample with { RefreshToken = $"refresh-{i}" });
            settings.Save(new AgentSettings($"https://sync.example.com/{i}/"));
        }

        var names = Directory.GetFiles(dir).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(new[] { SettingsStore.FileName, Path.GetFileName(tokens.File.Path) }.Order(), names);
    }

    [Fact]
    public void Atomic_write_replaces_the_content()
    {
        using var t = new TempTree();
        var path = t.File("a.txt", "old content that is longer");

        AtomicFile.Write(path, "new"u8);

        Assert.Equal("new", File.ReadAllText(path));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Windows_token_file_is_not_plaintext()
    {
        using var t = new TempTree();
        var file = SecretFile.ForCurrentOs(t.Root);
        Assert.IsType<DpapiSecretFile>(file);
        new SecretFileTokenStore(file).Save(Sample);

        var raw = File.ReadAllBytes(file.Path);
        foreach (var plain in new[] { Sample.RefreshToken, Sample.AccessToken, Sample.SessionId, "refreshToken" })
        {
            Assert.False(Contains(raw, Encoding.UTF8.GetBytes(plain)), $"'{plain}' found as UTF-8");
            Assert.False(Contains(raw, Encoding.Unicode.GetBytes(plain)), $"'{plain}' found as UTF-16");
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void Windows_tampered_token_file_is_reported_without_content()
    {
        using var t = new TempTree();
        var file = SecretFile.ForCurrentOs(t.Root);
        File.WriteAllBytes(file.Path, Encoding.UTF8.GetBytes("plain text, not a DPAPI blob"));

        var ex = Assert.Throws<InvalidDataException>(() => new SecretFileTokenStore(file).Load());
        Assert.Contains("dotclaude-sync login", ex.Message);
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public void Unix_token_file_is_0600_in_a_0700_folder()
    {
        using var t = new TempTree();
        var dir = Path.Combine(t.Root, "config");
        var file = SecretFile.ForCurrentOs(dir);
        Assert.IsType<OwnerOnlySecretFile>(file);

        new SecretFileTokenStore(file).Save(Sample);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.Path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public void Unix_overwrite_does_not_inherit_a_loose_mode()
    {
        using var t = new TempTree();
        var dir = Path.Combine(t.Root, "config");
        var file = SecretFile.ForCurrentOs(dir);
        var store = new SecretFileTokenStore(file);
        store.Save(Sample);

        // Someone loosened the file and the folder; the next save must not keep that.
        File.SetUnixFileMode(file.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.SetUnixFileMode(dir, (UnixFileMode)0b111_101_101);
        store.Save(Sample with { RefreshToken = "refresh-token-example-rotated" });

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.Path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
    }

    [UnixFact]
    [UnsupportedOSPlatform("windows")]
    public void Unix_atomic_write_creates_the_file_with_the_given_mode()
    {
        using var t = new TempTree();
        var path = Path.Combine(t.Root, "secret");

        AtomicFile.Write(path, "x"u8, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    private static bool Contains(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;
}

public class ConfigPathsTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    [Fact]
    public void Override_variable_wins()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dcs-config");
        Assert.Equal(dir, ConfigPaths.Resolve(Env((ConfigPaths.OverrideVariable, dir)), true, "unused", "unused"));
        Assert.Equal(dir, ConfigPaths.Resolve(Env((ConfigPaths.OverrideVariable, dir)), false, "unused", "unused"));
    }

    [Fact]
    public void Windows_uses_appdata()
    {
        var appData = Path.Combine(Path.GetTempPath(), "AppData", "Roaming");
        Assert.Equal(Path.Combine(appData, "dotclaude-sync"), ConfigPaths.Resolve(Env(), true, appData, "unused"));
    }

    [Fact]
    public void Unix_uses_xdg_config_home_when_absolute()
    {
        var xdg = Path.Combine(Path.GetTempPath(), "xdg");
        Assert.Equal(Path.Combine(xdg, "dotclaude-sync"), ConfigPaths.Resolve(Env(("XDG_CONFIG_HOME", xdg)), false, string.Empty, "/home/example"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/config")]
    public void Unix_falls_back_to_dot_config(string? xdg)
    {
        var home = Path.Combine(Path.GetTempPath(), "home");
        var env = xdg is null ? Env() : Env(("XDG_CONFIG_HOME", xdg));
        Assert.Equal(Path.Combine(home, ".config", "dotclaude-sync"), ConfigPaths.Resolve(env, false, string.Empty, home));
    }
}
