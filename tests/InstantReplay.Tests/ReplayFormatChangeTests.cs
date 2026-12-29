using Aura.Core.Buffering;
using Aura.Core.Storage;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplayFormatChangeTests
{
    private const long MiB = 1L << 20;
    private const long Second = TimeSpan.TicksPerSecond;

    private static EncodedFrame Frame(byte value) => new([value], 0, 1, value * Second, Second, true);

    [Fact]
    public void Second_file_reserves_previous_payload_and_new_clip_with_one_margin_per_volume()
    {
        const long arena = 1472 * MiB;
        const long clip = 650 * MiB;
        const long history = 170 * MiB;
        long available = arena + clip + history + DiskSpace.SafetyMarginBytes;
        void Require(string volume) => DiskSpace.RequireFormatChange("clips", clip, history, "buffer", arena,
            dir => dir == "buffer" ? volume : "A", _ => available);
        Require("a");
        available--;
        Assert.Throws<InsufficientDiskSpaceException>(() => Require("a"));
        available = arena + DiskSpace.SafetyMarginBytes;
        Require("B");
        available--;
        Assert.Throws<InsufficientDiskSpaceException>(() => Require("B"));
        Assert.Throws<IOException>(() => DiskSpace.RequireFormatChange("clips", clip, history, "buffer", arena,
            _ => "A", _ => null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Disk_failure_falls_back_to_real_ram_budget_while_the_writer_reads_the_old_snapshot(bool lowSpace)
    {
        int mappings = 0;
        var buffer = new ReplayVideoBuffer((capacity, dir) =>
        {
            if (dir is null) return new NativeArenaStorage(capacity);
            mappings++;
            throw new IOException("injected mapping error after preflight");
        }) { MaxDurationTicks = 1800 * Second };
        try
        {
            buffer.Allocate(1_000_000, 5);
            buffer.Add(Frame(1));
            using var writer = buffer.PinReplay(Second, long.MaxValue, out long w);
            using var history = buffer.PinReplay(Second, long.MaxValue, out long h);
            const long rate = 128_000_000, available = 1024 * MiB;
            var result = buffer.ClearForFormatChange(rate, 1800, "test",
                (_, bytes) =>
                {
                    Assert.Equal(ReplayVideoBuffer.AllocatedCapacityBytes(rate, 1800, onDisk: true), bytes);
                    if (lowSpace) throw new InsufficientDiskSpaceException("low");
                }, ReplayVideoBuffer.MaximumCapacityBytes - available);
            Assert.Equal(lowSpace ? 0 : 1, mappings);
            Assert.NotNull(result.FallbackReason);
            Assert.False(result.OnDisk);
            Assert.False(buffer.OnDisk);
            Assert.Equal(result.Seconds * Second, buffer.MaxDurationTicks);
            Assert.True(buffer.CapacityBytes <= available);
            Assert.True(ReplayVideoBuffer.RequiredCapacityBytes(rate, result.Seconds + 1) > available);
            Assert.Equal(0, buffer.TotalBytes);
            buffer.Add(Frame(2));
            buffer.ReleaseSnapshot(h);
            history.Dispose();
            Assert.Equal(1, Assert.Single(writer).Span[0]);
            using var next = buffer.PinReplay(Second, long.MaxValue, out long n);
            buffer.ReleaseSnapshot(w);
            Assert.Equal(2, Assert.Single(next).Span[0]);
            buffer.ReleaseSnapshot(n);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Both_allocations_unavailable_keep_live_history_and_existing_lease()
    {
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 5 * Second };
        try
        {
            buffer.Allocate(1_000_000, 5);
            buffer.Add(Frame(1));
            long capacity = buffer.CapacityBytes;
            using var writer = buffer.PinReplay(Second, long.MaxValue, out long w);
            Assert.Throws<OutOfMemoryException>(() => buffer.ClearForFormatChange(128_000_000, 1800,
                "test", (_, _) => throw new InsufficientDiskSpaceException("low"), ReplayVideoBuffer.MaximumCapacityBytes));
            Assert.Equal(capacity, buffer.CapacityBytes);
            Assert.Equal(5 * Second, buffer.MaxDurationTicks);
            Assert.Equal(1, buffer.TotalBytes);
            buffer.Add(Frame(2));
            using var both = buffer.PinReplay(2 * Second, long.MaxValue, out long token);
            Assert.Equal(new byte[] { 1, 2 }, both.Select(f => f.Span[0]));
            Assert.Equal(1, Assert.Single(writer).Span[0]);
            buffer.ReleaseSnapshot(w);
            buffer.ReleaseSnapshot(token);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public async Task Replacing_a_mapped_file_keeps_both_readers_until_their_last_release()
    {
        string directory = Directory.CreateTempSubdirectory("Aura-FormatChange-").FullName;
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 5 * Second };
        using var checking = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        try
        {
            buffer.Allocate(1_000_000, 5, directory);
            buffer.Add(Frame(1));
            using var history = buffer.PinReplay(Second, long.MaxValue, out long h);
            using var writer = buffer.PinReplay(Second, long.MaxValue, out long w);
            var change = Task.Run(() => buffer.ClearForFormatChange(1_000_000, 5, directory, (dir, bytes) =>
            {
                DiskSpace.RequireFormatChange(directory, MiB, MiB, dir, bytes);
                checking.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }, 0));
            try
            {
                Assert.True(checking.Wait(TimeSpan.FromSeconds(5)));
                await Task.Run(() => buffer.ReleaseSnapshot(w)).WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(1, Assert.Single(writer).Span[0]);
            }
            finally { resume.Set(); }
            var result = await change;
            Assert.True(result.OnDisk);
            Assert.Null(result.FallbackReason);
            buffer.Add(Frame(2));
            buffer.ReleaseSnapshot(h);
            Assert.Equal(2, Directory.GetFiles(directory).Length);
            Assert.Equal(1, Assert.Single(history).Span[0]);
            history.Dispose();
            Assert.Equal(1, Assert.Single(writer).Span[0]);
            writer.Dispose();
            Assert.Single(Directory.GetFiles(directory));
            using var current = buffer.PinReplay(Second, long.MaxValue, out long n);
            Assert.Equal(2, Assert.Single(current).Span[0]);
            buffer.ReleaseSnapshot(n);
        }
        finally
        {
            buffer.Release();
            Directory.Delete(directory);
        }
    }
}
