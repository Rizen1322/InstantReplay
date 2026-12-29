using Aura.Core.Buffering;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplayBufferContinuityTests
{
    private const long Second = 10_000_000;
    private const long Bitrate = 10_000_000;

    [Fact]
    public void Pinned_buffer_counts_every_lost_packet_and_recovers_on_a_real_keyframe()
    {
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 3600 * Second };
        try
        {
            buffer.Allocate(1_000_000, 1);
            byte[] data = new byte[1 << 20];
            long frameTicks = Second / 60;
            void Add(int i, bool key = false) =>
                buffer.Add(new EncodedFrame(data, 0, data.Length, i * frameTicks, frameTicks, key));
            Add(-2);
            Add(-1);
            Add(0, true);
            using var pinned = buffer.PinReplay(Second, long.MaxValue, out long token);
            int capacity = (int)(buffer.CapacityBytes / data.Length);
            for (int i = 1; i < capacity + 90; i++) Add(i);
            Assert.Equal(2, buffer.WarmupFrames);
            Assert.Equal(1, buffer.OverflowEvents);
            Assert.Equal(89, buffer.WaitingForKeyframeFrames);
            Assert.Equal(90, buffer.DroppedFrames);
            Assert.Equal(90 * frameTicks, buffer.LostDurationTicks);
            buffer.ReleaseSnapshot(token);
            Add(capacity + 90);
            Assert.Equal(91, buffer.DroppedFrames);
            Add(capacity + 91, true);
            Add(capacity + 92);
            Assert.Equal(91, buffer.DroppedFrames);
            Assert.Equal((capacity + 92) * frameTicks, buffer.LatestDts);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Bad_packet_is_rejected_before_eviction_and_failed_idr_request_does_not_leak_a_snapshot()
    {
        var buffer = CreatePopulatedBuffer();
        int received = 0;
        buffer.KeyframeNeeded += () => throw new InvalidOperationException("Failed keyframe request");
        buffer.KeyframeNeeded += () => received++;
        try
        {
            long bytes = buffer.TotalBytes;
            long last = buffer.LatestDts!.Value;
            buffer.Add(new EncodedFrame([1], 0, 0, last + 1, 1, true));
            buffer.Add(new EncodedFrame([1], 1, 1000, last + 2, 1, true));
            Assert.Equal(2, buffer.DroppedFrames);
            Assert.Equal(1, received);
            Assert.Equal(bytes, buffer.TotalBytes);
            using var snapshot = buffer.TakeSnapshot(long.MaxValue, out long token);
            Assert.True(snapshot.Count > 0);
            Assert.Equal(2, received);
            buffer.ReleaseSnapshot(token);
            buffer.Add(new EncodedFrame([2], 0, 1, last + 3, 1, true));
            using var next = buffer.PinReplay(Second, long.MaxValue, out token);
            Assert.Single(next);
            buffer.ReleaseSnapshot(token);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void CompatibleCaptureRestartKeepsEncodedFramesInRam()
    {
        var buffer = CreatePopulatedBuffer();
        long bytes = buffer.TotalBytes;
        long duration = buffer.BufferedDurationTicks;

        bool retained = buffer.PrepareForCaptureRestart(
            formatCompatible: true, Bitrate, seconds: 5);

        Assert.True(retained);
        Assert.Equal(bytes, buffer.TotalBytes);
        Assert.Equal(duration, buffer.BufferedDurationTicks);
    }

    [Fact]
    public void IncompatibleCaptureRestartClearsVideoInRamWithoutSnapshotting()
    {
        var buffer = CreatePopulatedBuffer();

        bool retained = buffer.PrepareForCaptureRestart(
            formatCompatible: false, Bitrate, seconds: 5);

        Assert.False(retained);
        Assert.Equal(0, buffer.TotalBytes);
        Assert.Equal(0, buffer.BufferedDurationTicks);
    }

    [Fact]
    public void Buffer_without_keyframes_restarts_clean_and_asks_for_keyframe()
    {
        // Единственный ключевой кадр в начале, дальше одни P-кадры (сломанный GOP).
        // Арену заполняем ровно, следующий P-кадр требует места — вытеснение съедает
        // ключевой кадр, и в кольце не остаётся ни одного. Раньше голова оставалась
        // P-кадром: буфер формально непустой, но декодировать его нельзя, и повтор
        // молча начинался с «каши». Теперь буфер обязан очиститься и попросить ключ.
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 3600 * Second };
        buffer.Allocate(1_000_000, seconds: 1);
        int asked = 0;
        buffer.KeyframeNeeded += () => asked++;

        long capacity = buffer.CapacityBytes;
        int frameSize = (int)Math.Min(ArenaStorage.ChunkBytes, capacity / 4);
        Assert.Equal(0L, capacity % frameSize);
        var data = new byte[frameSize];

        buffer.Add(new EncodedFrame(data, 0, frameSize, 0, Second, IsKeyframe: true));
        for (int i = 1; i < capacity / frameSize; i++)
            buffer.Add(new EncodedFrame(data, 0, frameSize, i * Second, Second, IsKeyframe: false));
        Assert.Equal(capacity, buffer.TotalBytes);
        Assert.Equal(0, asked);
        long dropped = buffer.DroppedFrames;

        buffer.Add(new EncodedFrame(data, 0, frameSize, capacity / frameSize * Second, Second,
                                    IsKeyframe: false));

        Assert.Equal(1, asked);
        Assert.Equal(dropped + 1, buffer.DroppedFrames);
        Assert.Equal(0, buffer.TotalBytes);
        Assert.Equal(0, buffer.BufferedDurationTicks);
        using (var empty = buffer.TakeSnapshot(Second, out _))
            Assert.Empty(empty.Frames);

        // Следующий ключевой кадр принимается — буфер снова накапливает кадры.
        buffer.Add(new EncodedFrame(data, 0, frameSize, 100 * Second, Second, IsKeyframe: true));
        buffer.Add(new EncodedFrame(data, 0, frameSize, 101 * Second, Second, IsKeyframe: false));
        Assert.Equal(2L * frameSize, buffer.TotalBytes);

        using var snapshot = buffer.TakeSnapshot(Second, out _);
        Assert.Equal(2, snapshot.Count);
        Assert.True(snapshot[0].IsKeyframe, "новый повтор обязан начинаться с ключевого кадра");
    }

    private static ReplayVideoBuffer CreatePopulatedBuffer()
    {
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 5 * Second };
        buffer.Allocate(Bitrate, seconds: 5);
        byte[] data = new byte[64];
        buffer.Add(new EncodedFrame(data, 0, data.Length, 0, Second, IsKeyframe: true));
        buffer.Add(new EncodedFrame(data, 0, data.Length, Second, Second, IsKeyframe: false));
        return buffer;
    }
}
