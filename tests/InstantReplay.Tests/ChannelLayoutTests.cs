using Aura.Core.Audio;
using NAudio.Wave;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ChannelLayoutTests
{
    [Theory]
    [InlineData(3, 0x7)]   // FL, FR, FC
    [InlineData(5, 0x37)]  // 5.0
    [InlineData(6, 0x3f)]  // 5.1 back
    [InlineData(6, 0x60f)] // 5.1 side
    [InlineData(8, 0x63f)] // 7.1
    public void Dialogue_never_disappears_or_moves_to_one_side(int channels, int mask)
    {
        var format = new WaveFormatExtensible(48000, 32, channels, mask);
        Assert.Equal((uint)mask, AudioFormat.ChannelMask(format));
        var (left, right) = AudioFormat.StereoMatrix(channels, (uint)mask);
        Assert.Equal(0.707f, left[2]);
        Assert.Equal(left[2], right[2]);
        int index = 0;
        for (int bit = 0; bit < 18; bit++)
        {
            if ((mask & (1 << bit)) == 0) continue;
            Assert.Equal(bit is 0 or 2 or 4 or 9, left[index] > 0);
            Assert.Equal(bit is 1 or 2 or 5 or 10, right[index] > 0);
            index++;
        }
    }

    [Fact]
    public void Explicit_lfe_and_invalid_masks_do_not_create_dialogue()
    {
        Assert.Equal(0, AudioFormat.StereoMatrix(3, 0xb).Left[2]);
        Assert.Equal(0u, AudioFormat.ChannelMask(new WaveFormatExtensible(48000, 32, 3, 0xff)));
        Assert.Equal(0u, AudioFormat.ChannelMask(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)));
        Assert.Equal(0, AudioFormat.StereoMatrix(3).Right[2]);
    }

    [Fact]
    public void Mono_can_select_every_input_and_automatic_mix_excludes_lfe()
    {
        for (int i = 0; i < 6; i++)
        {
            var one = AudioFormat.MonoMatrix(6, 0x3f, i + 1);
            Assert.Equal(1, one[i]);
            Assert.Equal(1, one.Sum());
        }
        Assert.Equal([.25f, .25f, .25f, .25f], AudioFormat.MonoMatrix(4, 0x33, 0));
        Assert.Equal([.2f, .2f, .2f, 0f, .2f, .2f], AudioFormat.MonoMatrix(6, 0x3f, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioFormat.MonoMatrix(2, 3, 3));
    }
}
