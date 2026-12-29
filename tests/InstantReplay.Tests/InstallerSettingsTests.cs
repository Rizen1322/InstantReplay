using System.Text.Json;
using InstantReplaySetup;
using Xunit;

namespace InstantReplay.Tests;

public sealed class InstallerSettingsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("aura-setup-settings-");
    private string Settings => Path.Combine(_folder.FullName, "settings.json");
    private string Backup => Settings + ".bak";
    private const string Profile = """{"AutoStartWithWindows":true,"SaveRootPath":"X:/Видео","Future":{"Count":42}}""";

    [Theory]
    [InlineData("settings.json")]
    [InlineData("settings.json.bak")]
    public void Migration_cannot_publish_half_a_profile_or_create_autostart_defaults_before_retry(string busy)
    {
        var old = _folder.CreateSubdirectory("InstantReplay");
        var current = _folder.CreateSubdirectory("Aura");
        string source = Path.Combine(old.FullName, "settings.json");
        string migrated = Path.Combine(current.FullName, "settings.json");
        File.WriteAllText(source, Profile);
        File.WriteAllText(source + ".bak", """{"ReplayLengthSeconds":88}""");

        void Install()
        {
            InstallerSettings.MigrateFromInstantReplay(_folder.FullName, _ => { });
            InstallerSettings.ApplyAutostart(current.FullName, false);
        }

        using (File.Open(Path.Combine(old.FullName, busy), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(Install);
        Assert.Empty(current.GetFileSystemInfos());
        Install();
        using var settings = JsonDocument.Parse(File.ReadAllText(migrated));
        Assert.False(settings.RootElement.GetProperty("AutoStartWithWindows").GetBoolean());
        Assert.Equal("X:/Видео", settings.RootElement.GetProperty("SaveRootPath").GetString());
        Assert.Equal(42, settings.RootElement.GetProperty("Future").GetProperty("Count").GetInt32());
        Assert.Equal(File.ReadAllText(source + ".bak"), File.ReadAllText(migrated + ".bak"));
        Assert.Equal(Profile, File.ReadAllText(source));
        Assert.Equal(2, current.GetFiles().Length);
    }

    [Fact]
    public void Old_log_collision_and_locked_thumbnail_do_not_block_profile_recovery()
    {
        var old = _folder.CreateSubdirectory("InstantReplay");
        var current = _folder.CreateSubdirectory("Aura");
        File.WriteAllText(Path.Combine(old.FullName, "setup.log"), "old");
        File.WriteAllText(Path.Combine(current.FullName, "setup.log"), "current");
        File.WriteAllText(Path.Combine(old.FullName, "settings.json"), "{");
        File.WriteAllText(Path.Combine(old.FullName, "settings.json.bak"), Profile);
        var thumbs = old.CreateSubdirectory("thumbs");
        string locked = Path.Combine(thumbs.FullName, "one.thumb");
        File.WriteAllText(Path.Combine(thumbs.FullName, "two.thumb"), "copied");
        var warnings = new List<string>();
        using (File.Open(locked, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            InstallerSettings.MigrateFromInstantReplay(_folder.FullName, warnings.Add);
        Assert.Contains(locked, Assert.Single(warnings));
        Assert.Equal("copied", File.ReadAllText(Path.Combine(current.FullName, "thumbs", "two.thumb")));
        Assert.Equal("current", File.ReadAllText(Path.Combine(current.FullName, "setup.log")));
        Assert.Equal("{", File.ReadAllText(Path.Combine(current.FullName, "settings.json")));
        Assert.Equal(Profile, File.ReadAllText(Path.Combine(current.FullName, "settings.json.bak")));
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("settings.json.bak")]
    public void Existing_current_or_backup_profile_always_wins_over_the_old_installation(string existing)
    {
        var old = _folder.CreateSubdirectory("InstantReplay");
        var current = _folder.CreateSubdirectory("Aura");
        File.WriteAllText(Path.Combine(old.FullName, "settings.json"), Profile);
        string retained = Path.Combine(current.FullName, existing);
        File.WriteAllText(retained, """{"ReplayLengthSeconds":77}""");
        InstallerSettings.MigrateFromInstantReplay(_folder.FullName, _ => { });
        Assert.Equal("""{"ReplayLengthSeconds":77}""", File.ReadAllText(retained));
        Assert.Single(current.GetFiles());
    }

    [Fact]
    public void Missing_profiles_do_not_report_an_error_or_create_directories()
    {
        var warnings = new List<string>();
        Assert.Null(InstallerSettings.PreviousAutostart(_folder.FullName, warnings.Add));
        InstallerSettings.CheckStorageFolders(_folder.FullName, [_folder.FullName], warnings.Add);
        Assert.Empty(warnings);
        Assert.Empty(_folder.GetFileSystemInfos());
    }

    [Fact]
    public void Locked_profile_reports_the_failure_and_does_not_inherit_the_legacy_preference()
    {
        var warnings = new List<string>();
        var current = _folder.CreateSubdirectory("Aura");
        var legacy = _folder.CreateSubdirectory("InstantReplay");
        string file = Path.Combine(current.FullName, "settings.json");
        File.WriteAllText(file, Profile);
        File.WriteAllText(Path.Combine(legacy.FullName, "settings.json"), Profile);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(InstallerSettings.PreviousAutostart(_folder.FullName, warnings.Add));
        Assert.Contains(file, Assert.Single(warnings));
        Assert.Equal(Profile, File.ReadAllText(file));
    }

    [Fact]
    public void Duplicate_json_properties_trigger_backup_checks_without_overwriting_either_profile()
    {
        var warnings = new List<string>();
        string captured = Path.Combine(_folder.FullName, "app", "shots");
        string source = """{"AutoStartWithWindows":true,"AutoStartWithWindows":false}""";
        string backup = JsonSerializer.Serialize(new { ScreenshotFolder = captured });
        File.WriteAllText(Settings, source);
        File.WriteAllText(Backup, backup);
        var error = Assert.Throws<IOException>(() =>
            InstallerSettings.CheckStorageFolders(_folder.FullName, [_folder.FullName], warnings.Add));
        Assert.Contains(captured, error.Message);
        Assert.Contains(Settings, Assert.Single(warnings));
        Assert.ThrowsAny<JsonException>(() => InstallerSettings.ApplyAutostart(_folder.FullName, true));
        Assert.Equal(source, File.ReadAllText(Settings));
        Assert.Equal(backup, File.ReadAllText(Backup));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Fact]
    public void Installer_preserves_existing_preference_before_legacy_migration()
    {
        var old = _folder.CreateSubdirectory("InstantReplay");
        File.WriteAllText(Path.Combine(old.FullName, "settings.json"), Profile);
        Assert.True(InstallerSettings.PreviousAutostart(_folder.FullName));
        var current = _folder.CreateSubdirectory("Aura");
        File.WriteAllText(Path.Combine(current.FullName, "settings.json.bak"), Profile.Replace("true", "false"));
        Assert.False(InstallerSettings.PreviousAutostart(_folder.FullName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public void Autostart_is_applied_during_setup_before_any_first_launch(bool? requested)
    {
        bool? result = null;
        InstallerSettings.ApplyAutostart(_folder.FullName, requested, enabled =>
        {
            Assert.True(File.Exists(Settings));
            result = enabled;
        });
        Assert.Equal(requested, result);
        Assert.Equal(requested.HasValue, File.Exists(Settings));
    }

    [Theory]
    [InlineData(Profile)]
    [InlineData("{broken")]
    public void Update_never_touches_even_a_locked_or_corrupt_profile(string content)
    {
        File.WriteAllText(Settings, content);
        File.WriteAllText(Backup, Profile);
        using (File.Open(Settings, FileMode.Open, FileAccess.Read, FileShare.None))
            InstallerSettings.ApplyAutostart(_folder.FullName, null);
        Assert.Equal(content, File.ReadAllText(Settings));
        Assert.Equal(Profile, File.ReadAllText(Backup));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("[]")]
    [InlineData("null")]
    public void Damaged_profile_is_left_for_Aura_to_recover(string content)
    {
        File.WriteAllText(Settings, content);
        File.WriteAllText(Backup, Profile);
        Assert.ThrowsAny<JsonException>(() => InstallerSettings.ApplyAutostart(_folder.FullName, false));
        Assert.Equal(content, File.ReadAllText(Settings));
        Assert.Equal(Profile, File.ReadAllText(Backup));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_choice_preserves_unknown_fields_and_the_last_good_backup(bool primaryExists)
    {
        if (primaryExists) File.WriteAllText(Settings, Profile);
        File.WriteAllText(Backup, Profile);
        InstallerSettings.ApplyAutostart(_folder.FullName, false);
        using var updated = JsonDocument.Parse(File.ReadAllText(Settings));
        Assert.False(updated.RootElement.GetProperty("AutoStartWithWindows").GetBoolean());
        Assert.Equal("X:/Видео", updated.RootElement.GetProperty("SaveRootPath").GetString());
        Assert.Equal(42, updated.RootElement.GetProperty("Future").GetProperty("Count").GetInt32());
        Assert.Equal(Profile, File.ReadAllText(Backup));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Fact]
    public void Fresh_install_can_create_a_profile_but_an_update_cannot()
    {
        InstallerSettings.ApplyAutostart(_folder.FullName, null);
        Assert.Empty(_folder.GetFiles());
        InstallerSettings.ApplyAutostart(_folder.FullName, true);
        using var updated = JsonDocument.Parse(File.ReadAllText(Settings));
        Assert.True(updated.RootElement.GetProperty("AutoStartWithWindows").GetBoolean());
        Assert.Single(_folder.GetFiles());
    }

    [Theory]
    [InlineData("SaveRootPath", false)]
    [InlineData("ScreenshotFolder", false)]
    [InlineData("SaveRootPath", true)]
    [InlineData("ScreenshotFolder", true)]
    public void Empty_configured_storage_in_a_migrating_app_directory_blocks_replacement(string property, bool recover)
    {
        string installed = Path.Combine(_folder.FullName, "old");
        string destination = Path.Combine(_folder.FullName, "new");
        string path = Path.Combine(installed, "app", "nested", "..", "мои файлы");
        string profile = JsonSerializer.Serialize(new Dictionary<string, string> { [property] = path });
        File.WriteAllText(Settings, recover ? "{" : profile);
        if (recover) File.WriteAllText(Backup, profile);
        InstallerSettings.CheckStorageFolders(_folder.FullName, [destination]);
        var error = Assert.Throws<IOException>(() =>
            InstallerSettings.CheckStorageFolders(_folder.FullName, [destination, installed]));
        Assert.Contains(path, error.Message);
        Assert.Equal(recover ? "{" : profile, File.ReadAllText(Settings));
        if (recover) Assert.Equal(profile, File.ReadAllText(Backup));
        Assert.False(Directory.Exists(installed));
    }

    [Fact]
    public void Current_safe_folder_takes_precedence_over_the_old_backup_and_similar_path_prefixes_are_safe()
    {
        string app = Path.Combine(_folder.FullName, "app");
        string current = JsonSerializer.Serialize(new { SaveRootPath = app + "-data" });
        File.WriteAllText(Settings, current);
        File.WriteAllText(Backup, JsonSerializer.Serialize(new { SaveRootPath = app }));
        InstallerSettings.CheckStorageFolders(_folder.FullName, [_folder.FullName]);
        Assert.Equal(current, File.ReadAllText(Settings));
    }

    [Fact]
    public void Temporary_read_failure_does_not_replace_the_profile()
    {
        File.WriteAllText(Settings, Profile);
        using (File.Open(Settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => InstallerSettings.ApplyAutostart(_folder.FullName, false));
        Assert.Equal(Profile, File.ReadAllText(Settings));
        Assert.Single(_folder.GetFiles());
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
