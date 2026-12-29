using Aura.Core.Settings;
using Aura.Core.Storage;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplaySpaceTests
{
    private const long MiB = 1 << 20;

    [Theory]
    [InlineData(VideoCodec.H264)]
    [InlineData(VideoCodec.HEVC)]
    public void Switching_from_economy_to_quality_rechecks_clip_quota_before_encoder_restart(VideoCodec codec)
    {
        var s = new AppSettings { Codec = codec, BitrateMbps = 30, BitrateMode = BitrateMode.Quality,
            ReplayLengthSeconds = 180, ReplayBufferOnDisk = true, SaveRootPath = "clips" };
        const long quota = 1100 * MiB;
        long before = DiskSpace.ReplayClipBytes(s, 180, BitrateMode.Economy);
        long after = DiskSpace.ReplayClipBytes(s, 180);
        Assert.True(before + DiskSpace.SafetyMarginBytes < quota);
        Assert.True(after + DiskSpace.SafetyMarginBytes > quota);
        Assert.Throws<InsufficientDiskSpaceException>(() =>
            DiskSpace.RequireReplayModeChange(s, BitrateMode.Economy, 180, 0, _ => quota));

        // Ранее буфер перешёл на более короткое окно. Уже созданная арена
        // не требует места повторно, прежняя часть видео по-прежнему нужна.
        const long history = 40 * MiB;
        long free = DiskSpace.ReplayClipBytes(s, 90) + history + DiskSpace.SafetyMarginBytes;
        void Check() => DiskSpace.RequireReplayModeChange(s, BitrateMode.Economy, 90, history, path =>
        {
            Assert.Equal(s.SaveRootPath, path);
            return free;
        });
        Check();
        --free;
        Assert.Throws<InsufficientDiskSpaceException>(Check);
    }

    [Theory]
    [InlineData(VideoCodec.AV1, BitrateMode.Economy, BitrateMode.Quality)]
    [InlineData(VideoCodec.H264, BitrateMode.Quality, BitrateMode.Economy)]
    [InlineData(VideoCodec.HEVC, BitrateMode.Quality, BitrateMode.Quality)]
    public void Mode_change_without_a_higher_bitrate_ceiling_does_not_block_on_low_space(
        VideoCodec codec, BitrateMode before, BitrateMode after)
    {
        var s = new AppSettings { Codec = codec, BitrateMbps = 30, BitrateMode = after };
        DiskSpace.RequireReplayModeChange(s, before, 180, 0, _ => throw new InvalidOperationException());
    }

    [Fact]
    public void Same_volume_includes_arena_and_clip_but_only_one_margin()
    {
        const long arena = 1472 * MiB;
        long clip = DiskSpace.ReplayClipBytes(30_000_000, 180);
        Assert.True(clip > DiskSpace.ReplayClipBytes(30_000_000, 180, constantBitrate: true));
        long free = 1800 * MiB;
        void Check(string id) => DiskSpace.RequireReplay("clips", clip, "buffer", arena,
            path => path == "clips" ? "VolumeA" : id, _ => free);
        Assert.Throws<InsufficientDiskSpaceException>(() => Check("volumea"));
        Check("VolumeB");
        free = arena + clip + DiskSpace.SafetyMarginBytes;
        Check("VolumeA");
        free--;
        Assert.Throws<InsufficientDiskSpaceException>(() => Check("VolumeA"));
        DiskSpace.RequireReplay("clips", clip, "buffer", 0, _ => "VolumeA", _ => clip + DiskSpace.SafetyMarginBytes);
    }

    [Fact]
    public void Volume_resolution_handles_nonexistent_subdirectories()
    {
        var dir = Path.GetTempPath();
        Assert.Equal(DiskSpace.VolumeId(dir), DiskSpace.VolumeId(Path.Combine(dir, Guid.NewGuid().ToString(), "abc.mp4")));
    }

    [Fact]
    public void Access_error_tries_another_directory_on_the_same_volume_and_retries_publication()
    {
        var tried = new List<string>();
        string file = ReplayDestinations.Publish(Path.Combine("blocked", "a.mp4"), path =>
        {
            string dir = Path.GetDirectoryName(path)!;
            tried.Add(dir);
            return dir switch
            {
                "blocked" => throw new UnauthorizedAccessException(),
                "backup" => throw new IOException("rename failed"),
                "busy" => throw new IOException("write failed"),
                _ => path
            };
        }, ["backup", "busy", "ok"], (_, _) => { }, _ => "same");
        Assert.Equal(["blocked", "backup", "busy", "ok"], tried);
        Assert.Equal(Path.Combine("ok", "a.mp4"), file);
    }

    [Fact]
    public void Full_volume_is_skipped_and_all_failures_remain_available()
    {
        var tried = new List<string>();
        var error = Assert.Throws<IOException>(() => ReplayDestinations.Publish(Path.Combine("full", "a.mp4"),
            _ => throw new InsufficientDiskSpaceException("quota"), ["same", "other"],
            (_, directory) => tried.Add(directory), dir => dir == "other" ? "B" : "A"));
        Assert.Equal(["full", "other"], tried);
        Assert.Equal(2, Assert.IsType<AggregateException>(error.InnerException).InnerExceptions.Count);
    }
}
