using Aura.Core.Diagnostics;
using Aura.Core.Settings;
using Xunit;

namespace InstantReplay.Tests;

public class EncodeFileInputTests
{
    [Fact]
    public void Missing_dev_switch_bad_dimensions_and_overflow_are_not_valid_probes()
    {
        string[] args = ["--dev", EncodeFileInput.Switch, "clip.mp4", "0", "16", "Quality"];
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse(args[1..]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse(args[..^1]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "721"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "bad"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args[..3], "2147483647", "1", "Quality"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args[..3], "-1", "1", "Quality"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args[..4], "0", "Quality"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args[..5], "42"]));
        var input = EncodeFileInput.Parse([.. args, "--force-mft"]);
        Assert.Equal(1440, input.Height);
        Assert.Equal(BitrateMode.Quality, input.Mode);
        Assert.Equal(720, EncodeFileInput.Parse([.. args, "720"]).Height);
        Assert.Contains("fps=60", EncodeFileInput.Arguments(input.Path, 1280, 720, true));
    }

    [Fact]
    public void Explicit_baseline_and_output_paths_never_clobber_an_existing_file_or_recording()
    {
        string[] args = ["--dev", EncodeFileInput.Switch, "clip.mp4", "10", "30", "Economy", "1440"];
        var std = EncodeFileInput.Parse(args);
        Assert.True(std.PreferTenBit);
        Assert.Null(std.Report);
        Assert.Null(std.Clip);
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "--encode-clip"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "--encode-bits", "12"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "--encode-bits", "8", "--encode-bits", "10"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "--encode-codec", "H264", "--encode-bits", "10"]));
        Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse([.. args, "--encode-report", "wrong.txt"]));
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string report = Path.Combine(dir, "probe.json"), clip = Path.ChangeExtension(report, ".mp4");
            string[] output = [.. args, "--encode-codec", "H264", "--encode-report", report, "--encode-clip"];
            var x = EncodeFileInput.Parse(output);
            Assert.Equal(VideoCodec.H264, x.Codec);
            Assert.False(x.PreferTenBit);
            Assert.Equal(clip, x.Clip);
            foreach (var path in new[] { report, clip, clip + ".part" })
            {
                File.WriteAllText(path, "keep");
                Assert.Throws<ArgumentException>(() => EncodeFileInput.Parse(output));
                Assert.Equal("keep", File.ReadAllText(path));
                File.Delete(path);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Presentation_window_ignores_warmup_and_drain_and_allows_B_reordering()
    {
        const long start = 500_000_000;
        var window = new EncodeFileWindow();
        long T(int i) => start + i * TimeSpan.TicksPerSecond / 60;
        void Packet(int n, int d) => window.Add(new([], 0, 1000, T(n), 166666, n % 120 == 0, T(d)), start);
        Packet(-1, -3);
        Packet(0, -2);
        Packet(3, -1);
        Packet(1, 0);
        Packet(2, 1);
        for (int i = 4; i < 3601; ++i) Packet(i, i - 2);
        var r = window.Finish();
        Assert.Equal((3600, 0, 0, 0), (r.Packets, r.MissingSlots, r.ExtraPacketsInSlot, r.NonIncreasingDts));
        Assert.Equal(1, r.ReorderedPts);
        Assert.Equal(0, r.PtsBeforeDts);
        Assert.Equal(30, r.Keyframes);
        Assert.Equal(0.48, r.Mbps);
        Assert.All(r.MbpsPerTenSeconds, b => Assert.Equal(0.48, b));
    }

    [Fact]
    public void Counting_packets_alone_cannot_hide_a_gap_or_bad_decode_timestamps()
    {
        var window = new EncodeFileWindow();
        for (int i = 0; i < 3600; i++)
        {
            long t = (i == 27 ? 26 : i) * 10_000_000L / 60;
            window.Add(new([], 0, 5000, t, 166666, false, t + (i == 40 ? 1 : 0)), 0);
        }
        var r = window.Finish();
        Assert.Equal((3600, 1, 1, 1), (r.Packets, r.MissingSlots, r.ExtraPacketsInSlot, r.LongestMissingSlots));
        Assert.Equal((1, 1), (r.NonIncreasingDts, r.PtsBeforeDts));
    }

    [Fact]
    public void Partial_frame_cannot_be_mistaken_for_clean_eof()
    {
        var frame = new byte[6];
        using var source = new MemoryStream(new byte[11]);
        Assert.True(EncodeFileInput.ReadFrame(source, frame));
        Assert.Throws<EndOfStreamException>(() => EncodeFileInput.ReadFrame(source, frame));
        Assert.False(EncodeFileInput.ReadFrame(source, frame));
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 1800, 100)]
    [InlineData(1, 3600, 100)]
    [InlineData(0, 3600, 0)]
    [InlineData(0, 3601, 100)]
    public void Incomplete_or_failed_runs_never_pass(int exitCode, int frames, long encodedBytes)
    {
        Assert.Throws<InvalidDataException>(() => EncodeFileInput.Validate(exitCode, frames, encodedBytes));
        EncodeFileInput.Validate(0, 3600, 100);
    }
}
