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
