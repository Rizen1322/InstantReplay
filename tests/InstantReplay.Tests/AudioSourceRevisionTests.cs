using Aura.Core.Audio;
using Xunit;

namespace InstantReplay.Tests;

public sealed class AudioSourceRevisionTests
{
    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(3950, 2, true)]
    [InlineData(3950, 1, false)]
    public void Pending_audio_survives_replacement_and_never_doubles(int offsetMs, int channels, bool newPacketFirst)
    {
        const long origin = 123456789;
        long offset = origin + offsetMs * TimeSpan.TicksPerMillisecond;
        var old = new AudioTimeline(origin, channels);
        var current = new AudioTimeline(origin, channels);
        old.Push(Enumerable.Repeat(.2f, 9600 * channels).ToArray(), 9600, 48000, offset, false);
        void FirstPacket() => current.Push(Enumerable.Repeat(.7f, 4800 * channels).ToArray(), 4800, 48000,
            offset + TimeSpan.TicksPerMillisecond * 150, false);
        if (newPacketFirst) FirstPacket();
        current.InheritPending(old, offset + 10 * TimeSpan.TicksPerMillisecond);
        if (!newPacketFirst) FirstPacket();
        float[] buffer = new float[480 * channels];
        foreach (int block in new[] { 1, 5, 14, 16, 20 })
        {
            current.Read(offsetMs * 48L + block * 480, buffer, 480);
            float expected = block < 15 ? .2f : .7f;
            Assert.All(buffer, x => Assert.InRange(x, expected - .001f, expected + .001f));
        }
    }

    [Fact]
    public void Changes_during_open_and_teardown_are_not_lost()
    {
        var source = new AudioSourceRevision();
        Assert.True(source.Request(1));
        long opened = source.Current;
        Assert.False(source.Request(1)); // B while opening A
        Assert.NotEqual(opened, source.Current);
        opened = source.Current; // B published
        Assert.False(source.Request(1)); // C while closing A
        Assert.True(source.Finish(1, opened, false));
        Assert.True(source.Request(1));
        Assert.False(source.Finish(1, source.Current, false));
    }

    [Fact]
    public void Previous_session_cannot_release_a_new_worker_or_steal_a_retry()
    {
        var source = new AudioSourceRevision();
        Assert.True(source.Request(1));
        long stale = source.Current;
        Assert.True(source.Request(2));
        Assert.False(source.Finish(1, stale, true));
        Assert.False(source.Request(2));
        Assert.True(source.Finish(2, source.Current, true));
    }
}
