using Aura.Core.Encoding;
using Aura.Core.Hotkeys;
using Aura.Core.Settings;
using System.Text.Json;
using Xunit;

namespace InstantReplay.Tests;

public sealed class DesktopSettingsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("aura-preferences-");
    private string Profile => Path.Combine(_root.FullName, "settings.json");
    private string Clips => Path.Combine(_root.FullName, "preferred");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_failure_suspends_capture_and_preserves_startup_until_the_profile_returns(bool locked)
    {
        using var settings = new SettingsManager(_root.FullName, isolated: false, defaultRecordings: Clips);
        string valid = JsonSerializer.Serialize(new
        {
            AutoStartWithWindows = true, CaptureMicrophone = false, CaptureGameAudio = true,
            AutoStartReplayBuffer = true, ReplayLengthSeconds = 88, SaveRootPath = Clips
        });
        string original = locked ? valid : "{corrupt";
        File.WriteAllText(Profile, original);
        File.WriteAllText(Profile + ".bak", "[");
        using (locked ? File.Open(Profile, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            settings.Load();

        Assert.True(settings.ReadFailed);
        Assert.False(settings.Current.AutoStartReplayBuffer);
        Assert.False(settings.Current.CaptureGameAudio);
        Assert.False(settings.Current.CaptureMicrophone);
        Assert.Null(settings.WindowsStartupPreference);
        Assert.False(settings.Update(s => s.StartMinimizedToTray = true, "system").Saved);
        Assert.Null(settings.WindowsStartupPreference);
        Assert.False(settings.FlushDeferred());
        Assert.Equal(original, File.ReadAllText(Profile));
        Assert.Equal("[", File.ReadAllText(Profile + ".bak"));

        File.WriteAllText(Profile, valid);
        settings.Load();
        Assert.False(settings.ReadFailed);
        Assert.True(settings.WindowsStartupPreference);
        Assert.True(settings.Current.AutoStartReplayBuffer);
        Assert.True(settings.Current.CaptureGameAudio);
        Assert.False(settings.Current.CaptureMicrophone);
        Assert.Equal(88, settings.Current.ReplayLengthSeconds);
    }

    [Fact]
    public void New_profile_explicit_startup_and_reset_are_distinct_from_recovery_defaults()
    {
        using var settings = new SettingsManager(_root.FullName, isolated: false, defaultRecordings: Clips);
        settings.Load();
        Assert.False(settings.ReadFailed);
        Assert.False(settings.WindowsStartupPreference);
        Assert.True(settings.Current.AutoStartReplayBuffer);
        File.WriteAllText(Profile, "{");
        settings.Load();
        Assert.True(settings.ReadFailed);
        Assert.Null(settings.WindowsStartupPreference);
        Assert.False(settings.Update(s => s.AutoStartWithWindows = true, "system").Saved);
        Assert.True(settings.WindowsStartupPreference);
        Assert.False(settings.Update(s => s.AutoStartWithWindows = false, "system").Saved);
        Assert.False(settings.WindowsStartupPreference);
        Assert.True(settings.Reset().Succeeded);
        Assert.False(settings.ReadFailed);
        Assert.False(settings.WindowsStartupPreference);
        Assert.True(settings.Current.AutoStartReplayBuffer);
        settings.Load();
        Assert.False(settings.ReadFailed);
        Assert.True(settings.Current.AutoStartReplayBuffer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Development_profile_checks_directory_boundaries_before_probing(bool useSibling, bool screenshotOnly)
    {
        string profile = Directory.CreateDirectory(Path.Combine(_root.FullName, "Data")).FullName;
        string outside = useSibling ? Path.Combine(_root.FullName, "Data2") : Path.Combine(profile, "..", "Real");
        string inside = Path.Combine(profile, "clips");
        string path = Path.Combine(profile, "settings.json");
        using var settings = new SettingsManager(profile);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            SaveRootPath = screenshotOnly ? inside : outside, ScreenshotFolder = screenshotOnly ? outside : inside,
            AutoStartReplayBuffer = true
        }));
        settings.Load(restrictOutputToProfile: true);
        Assert.False(settings.ReadFailed);
        Assert.False(settings.Current.AutoStartReplayBuffer);
        Assert.Equal(Path.Combine(profile, "out"), settings.Current.ConfiguredSaveRootPath);
        Assert.Equal(settings.Current.ConfiguredSaveRootPath, settings.Current.ScreenshotFolder);
        Assert.False(Directory.Exists(outside));
        Assert.False(Directory.Exists(inside));
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            SaveRootPath = inside, ScreenshotFolder = inside, AutoStartReplayBuffer = true
        }));
        settings.Load(restrictOutputToProfile: true);
        Assert.True(settings.Current.AutoStartReplayBuffer);
        Assert.Equal(inside, settings.Current.ConfiguredSaveRootPath);
        Assert.True(Directory.Exists(inside));
    }

    [Fact]
    public void Isolated_profile_never_requests_windows_startup()
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        Assert.True(settings.Update(s => s.AutoStartWithWindows = true, "system").Saved);
        Assert.Null(settings.WindowsStartupPreference);
    }

    [Theory]
    [InlineData("GameOnly", true)]
    [InlineData("MicOnly", false)]
    public void Unrelated_saves_preserve_the_muted_audio_warning_until_an_explicit_choice(string mode, bool mic)
    {
        using var settings = new SettingsManager(_root.FullName);
        File.WriteAllText(Profile, JsonSerializer.Serialize(new
        {
            CaptureGameAudio = !mic, CaptureMicrophone = mic, TrackMode = mode
        }));
        settings.Load();
        Assert.True(settings.AudioNeedsReview);
        Assert.True(settings.Update(s => s.LastSeenVersion = "1.2.3", "app").Succeeded);
        settings.Load();
        Assert.True(settings.AudioNeedsReview);
        Assert.False(settings.Current.CaptureMicrophone);
        Assert.False(settings.Current.CaptureGameAudio);
        Assert.True(settings.Update(s =>
        {
            s.CaptureGameAudio = true;
            s.TrackMode = AudioTrackMode.GameOnly;
        }, "audio").Succeeded);
        settings.Load();
        Assert.False(settings.AudioNeedsReview);
        Assert.False(settings.Current.CaptureMicrophone);
        Assert.True(settings.Current.CaptureGameAudio);
    }

    [Fact]
    public void Failed_replace_remains_pending_and_retry_persists_the_last_change()
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        Assert.True(settings.Update(s => s.ReplayLengthSeconds = 81).Succeeded);
        int applied = 0, statusChanged = 0;
        settings.Changed += _ => applied++;
        settings.PersistenceChanged += () => statusChanged++;
        using (File.Open(Profile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (!OperatingSystem.IsWindows()) return;
            var result = settings.Update(s => s.ReplayLengthSeconds = 99, "video");
            Assert.False(result.Saved);
            Assert.True(result.Applied);
            Assert.True(settings.SavePending);
            Assert.NotNull(settings.LastWriteError);
            Assert.Equal(81, SettingsManager.Deserialize(File.ReadAllText(Profile)).ReplayLengthSeconds);
        }
        Assert.True(settings.FlushDeferred());
        Assert.Equal(1, applied);
        Assert.Equal(2, statusChanged);
        Assert.False(settings.SavePending);
        Assert.Null(settings.LastWriteError);
        settings.Load();
        Assert.Equal(99, settings.Current.ReplayLengthSeconds);
    }

    [Fact]
    public void A_listener_error_is_distinct_from_a_write_error()
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        settings.Changed += _ => throw new IOException("pipeline");
        var result = settings.Update(s => s.ReplayLengthSeconds = 83);
        Assert.True(result.Saved);
        Assert.False(result.Applied);
        Assert.False(settings.SavePending);
        Assert.Equal(83, SettingsManager.Deserialize(File.ReadAllText(Profile)).ReplayLengthSeconds);
    }

    [Fact]
    public async Task Reapplying_the_same_audio_and_video_snapshot_retries_the_failed_group_only()
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        int attempts = 0;
        var seen = new List<string>();
        settings.Changed += group =>
        {
            if (group == "video" && ++attempts == 1) throw new IOException("pipeline");
        };
        settings.Changed += seen.Add;
        var initial = await settings.ApplyAsync(s =>
        {
            s.BitrateMbps = 44;
            s.CaptureGameAudio = false;
            s.CaptureMicrophone = true;
            s.TrackMode = AudioTrackMode.MicOnly;
        }, "video");
        Assert.True(initial.Saved);
        Assert.False(initial.Applied);
        Assert.Equal("pipeline", settings.LastApplyError);
        settings.Update(s => s.Theme = AppTheme.Light, "ui");
        Assert.Equal("pipeline", settings.LastApplyError);
        Assert.True((await settings.RetryFailedAsync()).Succeeded);
        Assert.True((await settings.RetryFailedAsync()).Succeeded);
        Assert.Equal(["video", "ui", "video"], seen);
        Assert.Null(settings.LastApplyError);
        Assert.True(settings.Current.CaptureMicrophone);
        Assert.Equal(AudioTrackMode.MicOnly, settings.Current.TrackMode);
        Assert.Equal(44, settings.Current.BitrateMbps);
    }

    [Fact]
    public async Task An_unavailable_folder_chosen_after_load_reports_failure_and_can_be_retried()
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        string fallback = settings.Current.SaveRootPath;
        File.WriteAllText(Clips, "disconnected");
        var result = settings.Update(s => s.SaveRootPath = Clips, "storage");
        Assert.True(result.Saved);
        Assert.False(result.Applied);
        Assert.NotNull(settings.LastApplyError);
        Assert.False((await settings.RetryFailedAsync()).Applied);
        Assert.Equal(fallback, settings.Current.SaveRootPath);
        File.Delete(Clips);
        Assert.True((await settings.RetryFailedAsync()).Succeeded);
        Assert.Null(settings.LastApplyError);
        Assert.Equal(Clips, settings.Current.SaveRootPath);
        Assert.Empty(Directory.GetFiles(Clips));
    }

    [Fact]
    public void Corrupt_primary_and_a_temporarily_locked_backup_never_overwrite_the_backup()
    {
        using var settings = new SettingsManager(_root.FullName);
        string backup = Profile + ".bak";
        string valid = JsonSerializer.Serialize(new { SaveRootPath = Clips, ReplayLengthSeconds = 73 });
        File.WriteAllText(Profile, "{");
        File.WriteAllText(backup, valid);
        using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            settings.Load();
            Assert.True(settings.ReadFailed);
            Assert.False(settings.Update(s => s.ReplayLengthSeconds = 41).Saved);
        }
        Assert.False(settings.FlushDeferred());
        Assert.Equal(valid, File.ReadAllText(backup));
        settings.Load();
        Assert.False(settings.ReadFailed);
        Assert.Equal(73, settings.Current.ReplayLengthSeconds);
        Assert.Equal(valid, File.ReadAllText(Profile));
    }

    [Fact]
    public void A_failed_primary_repair_preserves_the_good_backup_on_retry()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var settings = new SettingsManager(_root.FullName);
        string backup = Profile + ".bak";
        string valid = JsonSerializer.Serialize(new { SaveRootPath = Clips, ReplayLengthSeconds = 73 });
        File.WriteAllText(Profile, "{");
        File.WriteAllText(backup, valid);
        using (File.Open(Profile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.Load();
            Assert.True(settings.SavePending);
            Assert.NotNull(settings.LastWriteError);
            Assert.Equal(73, settings.Current.ReplayLengthSeconds);
        }
        Assert.True(settings.Update(s => s.ReplayLengthSeconds = 89).Saved);
        Assert.Equal(89, SettingsManager.Deserialize(File.ReadAllText(Profile)).ReplayLengthSeconds);
        Assert.Equal(valid, File.ReadAllText(backup));
    }

    [Fact]
    public async Task Applying_multiple_pages_sends_one_snapshot_and_serializes_slow_listeners()
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        using var release = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(string Group, int Rate, int Volume)> seen = [];
        settings.Changed += group =>
        {
            seen.Add((group, settings.Current.BitrateMbps, settings.Current.MicVolumePercent));
            if (group != "video") return;
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        var first = settings.ApplyAsync(s => { s.BitrateMbps = 60; s.MicVolumePercent = 43; }, "video");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = settings.ApplyAsync(s => s.MicVolumePercent = 55, "audio");
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        release.Set();
        Assert.True((await first).Succeeded);
        Assert.True((await second).Succeeded);
        Assert.Equal(new[] { ("video", 60, 43), ("audio", 60, 55) }, seen);
    }

    [Fact]
    public void Disconnected_folder_remains_configured_and_reconnect_resumes_the_original_destination()
    {
        using var settings = new SettingsManager(_root.FullName);
        File.WriteAllText(Clips, "disconnected");
        File.WriteAllText(Profile, JsonSerializer.Serialize(new { SaveRootPath = Clips }));
        settings.Load();
        Assert.NotNull(settings.RecordingFolderError);
        Assert.NotEqual(Clips, settings.Current.SaveRootPath);
        string fallback = settings.Current.SaveRootPath, shots = settings.Current.ScreenshotFolder;
        Assert.False(settings.CanPruneThumbnails(fallback, shots));
        Assert.Equal(Clips, settings.Current.ConfiguredSaveRootPath);
        Assert.True(settings.Update(s => s.Theme = AppTheme.Light, "ui").Saved);
        Assert.Equal(Clips, SettingsManager.Deserialize(File.ReadAllText(Profile)).SaveRootPath);
        Assert.False(settings.RetryRecordingFolder());
        File.Delete(Clips);
        Assert.True(settings.RetryRecordingFolder());
        Assert.False(settings.CanPruneThumbnails(fallback, shots));
        Assert.False(settings.CanPruneThumbnails(Clips, shots + "-moved"));
        Assert.True(settings.CanPruneThumbnails(Clips, shots));
        Assert.Null(settings.RecordingFolderError);
        Assert.Equal(Clips, settings.Current.SaveRootPath);
        settings.Load();
        Assert.Equal(Clips, settings.Current.SaveRootPath);
    }

    [Fact]
    public void Explicit_new_folder_cancels_the_temporary_substitution()
    {
        using var settings = new SettingsManager(_root.FullName);
        File.WriteAllText(Clips, "disconnected");
        File.WriteAllText(Profile, JsonSerializer.Serialize(new { SaveRootPath = Clips }));
        settings.Load();
        string selected = Path.Combine(_root.FullName, "selected");
        settings.Update(s => s.SaveRootPath = selected, "storage");
        File.Delete(Clips);
        Assert.False(settings.RetryRecordingFolder());
        Assert.Equal(selected, settings.Current.SaveRootPath);
        Assert.Null(settings.RecordingFolderError);
    }

    [Fact]
    public void Neither_folder_available_does_not_crash_load()
    {
        using var settings = new SettingsManager(_root.FullName);
        File.WriteAllText(Clips, "disconnected");
        File.WriteAllText(Path.Combine(_root.FullName, "out"), "disconnected");
        File.WriteAllText(Profile, JsonSerializer.Serialize(new { SaveRootPath = Clips }));
        settings.Load();
        Assert.NotNull(settings.RecordingFolderError);
        Assert.Equal(Clips, settings.Current.SaveRootPath);
        Assert.False(settings.ReadFailed);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(20)]
    public void Explicit_attachment_limits_survive_reload(int limit)
    {
        using var settings = new SettingsManager(_root.FullName);
        settings.Load();
        Assert.Equal(20, settings.Current.AttachmentSizeMb);
        settings.Update(s => s.AttachmentSizeMb = limit);
        settings.Load();
        Assert.Equal(limit, settings.Current.AttachmentSizeMb);
    }

    [Fact]
    public void Quality_tier_is_taken_from_the_old_resolution_and_never_guessed_for_manual_values()
    {
        var s = new AppSettings { VerticalResolution = 1080, Fps = 60, Codec = VideoCodec.HEVC, BitrateMbps = 20 };
        var tier = RecordingQualityPolicy.SelectedTier(s);
        Assert.Equal(RecordingQualityTier.Normal, tier);
        s.VerticalResolution = 2160;
        s.BitrateMbps = RecordingQualityPolicy.BitrateMbps(tier!.Value, s.VerticalResolution, s.Fps, s.Codec);
        Assert.Equal(60, s.BitrateMbps);
        Assert.Equal(20, RecordingQualityPolicy.BitrateMbps(RecordingQualityPolicy.SelectedTier(s)!.Value, 1080, 60, s.Codec));
        s.ManualBitrate = true;
        Assert.Null(RecordingQualityPolicy.SelectedTier(SettingsManager.Deserialize(JsonSerializer.Serialize(s))));
    }

    [Theory]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Ж")]
    [InlineData("Ctrl+۱")]
    [InlineData("Ctrl+Unknown")]
    [InlineData("Ctrl++X")]
    [InlineData("Alt+Alt+W")]
    [InlineData(null)]
    public void Corrupt_bindings_cannot_open_an_always_on_microphone(string? text)
    {
        var settings = SettingsManager.Deserialize(JsonSerializer.Serialize(new
            { HotkeySaveReplay = (string?)null, HotkeyPushToTalk = text }));
        settings.Normalize();
        Assert.True(settings.HasPushToTalk);
        Assert.True(settings.InvalidPushToTalk);
        Assert.False(HotkeyParser.TryParse(text, out _));
        Assert.All(HotkeyConflicts.Bindings(settings), b => Assert.NotNull(b.Combo));
        settings.HotkeyPushToTalk = "";
        Assert.False(settings.HasPushToTalk);
        Assert.False(settings.InvalidPushToTalk);
    }

    [Theory]
    [InlineData("W")]
    [InlineData("Ctrl+C")]
    [InlineData("Alt+F9")]
    [InlineData("PrintScreen")]
    public void Assignment_is_cancelable_and_confirmed_replacement_removes_duplicates(string text)
    {
        var settings = new AppSettings();
        Assert.Null(HotkeyConflicts.PrepareAssignment(settings, HotkeyAction.SaveReplay, text, _ => false));
        Assert.Equal("Alt+F10", settings.HotkeySaveReplay);
        Assert.Equal("Alt+F9", settings.HotkeyStartRecording);
        Assert.Equal("PrintScreen", settings.HotkeyScreenshotRegion);
        HotkeyConflicts.PrepareAssignment(settings, HotkeyAction.SaveReplay, text, _ => true)!(settings);
        Assert.Equal(text, settings.HotkeySaveReplay);
        Assert.Empty(HotkeyConflicts.FindDuplicates(HotkeyConflicts.Bindings(settings)));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
