using System.Collections.Concurrent;
using Aura.Core.Buffering;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ArenaFlushQueueTests
{
    [Fact]
    public async Task Blocked_disk_coalesces_laps_and_holds_mapping_until_the_last_write()
    {
        var owner = new TestArena();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var calls = new ConcurrentQueue<int>();
        var queue = new ArenaFlushQueue(owner, index =>
        {
            calls.Enqueue(index);
            if (entered.TrySetResult()) release.Wait(TimeSpan.FromSeconds(15));
            if (index == 2) throw new IOException("Simulated flush failure");
        });

        queue.Enqueue(0);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 1; i < 128; i++) queue.Enqueue(i % 4);
            owner.Release();
            Assert.False(owner.Freed.Task.IsCompleted);
            Assert.Equal(new[] { 0 }, calls);
        }
        finally { release.Set(); }

        await owner.Freed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { 0, 1, 2, 3, 0 }, calls);
        Assert.Throws<ObjectDisposedException>(() => queue.Enqueue(1));
    }

    [Fact]
    public async Task Concurrent_laps_do_not_lose_the_last_write_or_a_worker_reference()
    {
        var owner = new TestArena();
        int[] changed = new int[4], flushed = new int[4];
        var queue = new ArenaFlushQueue(owner, chunk =>
            Volatile.Write(ref flushed[chunk], Volatile.Read(ref changed[chunk])));
        for (int lap = 0; lap < 12; lap++)
        {
            Parallel.For(0, 256, i =>
            {
                Interlocked.Increment(ref changed[i % 4]);
                queue.Enqueue(i % 4);
            });
            await Task.Yield();
        }
        owner.Release();
        await owner.Freed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(changed, flushed);
        Assert.Equal(1, owner.Frees);
    }

    private sealed class TestArena() : ArenaStorage(4L * ArenaStorage.ChunkBytes)
    {
        public readonly TaskCompletionSource Freed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Frees;
        public override IntPtr Base => IntPtr.Zero;
        public override int ResidentChunks => 0;
        public override void EnsureChunk(int index) { }
        public override void Prepare(int index) { }
        public override void ReleaseChunk(int index) { }
        protected override void Free()
        {
            Interlocked.Increment(ref Frees);
            Freed.TrySetResult();
        }
    }
}
