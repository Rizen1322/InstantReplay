using System.Runtime.InteropServices;
using Aura.Core.Audio;
using Xunit;

namespace InstantReplay.Tests;

public sealed class LimiterParityTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(10)]
    public void Isolated_peak_has_linked_stereo_gain_and_never_exceeds_pcm_ceiling(float peak)
    {
        float[] block = new float[960];
        block[200] = peak;
        block[201] = -.25f * peak;
        var limiter = new Limiter(2);
        limiter.Process(block, 480);
        int at = 2 * (100 + Limiter.LookaheadFrames);
        Assert.InRange(block[at], .89099f, .891f);
        Assert.InRange(Math.Abs(block[at + 1] + block[at] / 4), 0, 1e-6f);
        Assert.Equal(2, block.Count(sample => sample != 0));
        Assert.InRange(limiter.MinGain, 0, .891f / peak);
    }

    [Fact]
    public void Nonfinite_input_does_not_poison_later_audio()
    {
        var samples = new float[240];
        samples[0] = float.PositiveInfinity;
        samples[1] = float.NegativeInfinity;
        samples[2] = float.NaN;
        samples[3] = 0.5f;
        new Limiter(1).Process(samples, samples.Length);
        Assert.All(samples, x => Assert.True(float.IsFinite(x)));
        Assert.Equal(.5f, samples[Limiter.LookaheadFrames + 3]);
    }

    [Theory]
    [InlineData(1, 44100)]
    [InlineData(1, 48000)]
    [InlineData(2, 48000)]
    [InlineData(2, 96000)]
    public void Sliding_minimum_matches_full_scan_sample_for_sample(int channels, int rate)
    {
        const int frames = 48000;
        const int window = 96;
        const float threshold = 0.891f;
        var random = new Random(433);
        var source = new float[frames * channels];
        for (int i = 0; i < source.Length; i++)
        {
            int frame = i / channels;
            source[i] = (frame / 6000) switch
            {
                0 => 0,
                1 => .5f * MathF.Sin(i * .05f),
                2 => frame % 193 is 0 or 95 or 96 ? -1.8f : .1f,
                3 => frame % 2 == 0 ? 1.7f : -1.7f,
                4 => frame % 2 == 0 ? threshold : MathF.BitIncrement(threshold),
                5 => 2f - frame % 1000 * .001f,
                6 => 4 * random.NextSingle() - 2,
                _ => .4f
            };
        }

        // Эталон заново просматривает всё окно на каждом кадре. Задержку
        // проверяем по исходному массиву, без кольца из боевого лимитера.
        var required = new float[frames];
        var expected = new float[source.Length];
        float attack = 1f - MathF.Exp(-4f / window);
        float release = 1f - MathF.Exp(-1f / (0.150f * rate));
        float gain = 1f, min = 1f;
        for (int f = 0; f < frames; f++)
        {
            float peak = 0;
            for (int c = 0; c < channels; c++)
                peak = Math.Max(peak, MathF.Abs(source[f * channels + c]));
            required[f] = peak > threshold ? threshold / peak : 1f;
            float target = 1f;
            for (int i = Math.Max(0, f + 1 - window); i <= f; i++)
                if (required[i] < target) target = required[i];
            gain += (target - gain) * (target < gain ? attack : release);
            if (f >= window) gain = Math.Min(gain, required[f - window]);
            min = Math.Min(min, gain);
            for (int c = 0; c < channels; c++)
            {
                int i = f * channels + c;
                if (f >= window) expected[i] = Math.Clamp(source[i - window * channels] * gain, -threshold, threshold);
            }
        }

        foreach (int block in new[] { 1, 7, 95, 96, 97, 480, 1009 })
        {
            var actual = source.ToArray();
            var limiter = new Limiter(channels, rate);
            for (int f = 0; f < frames; f += block)
            {
                int count = Math.Min(block, frames - f);
                limiter.Process(actual.AsSpan(f * channels, count * channels), count);
            }
            Assert.Equal(min, limiter.MinGain);
            Assert.True(MemoryMarshal.AsBytes<float>(expected).SequenceEqual(MemoryMarshal.AsBytes<float>(actual)),
                $"Different PCM with block size {block}");
        }
    }
}
