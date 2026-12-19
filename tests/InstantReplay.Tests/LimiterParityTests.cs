using System.Runtime.InteropServices;
using Aura.Core.Audio;
using Xunit;

namespace InstantReplay.Tests;

public sealed class LimiterParityTests
{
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
            min = Math.Min(min, gain);
            for (int c = 0; c < channels; c++)
            {
                int i = f * channels + c;
                if (f >= window) expected[i] = Math.Clamp(source[i - window * channels] * gain, -1f, 1f);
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
