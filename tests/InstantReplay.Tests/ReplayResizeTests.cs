using System.Runtime.InteropServices;
using Aura.Core.Buffering;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplayResizeTests
{
    private const long Second = TimeSpan.TicksPerSecond;

    private static EncodedFrame Frame(byte value) => new([value], 0, 1, value * Second, Second, value == 1);

    [Fact]
    public async Task Slow_migration_allows_new_frames_and_keeps_old_readers_alive()
    {
        using var copying = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int created = 0;
        var buffer = new ReplayVideoBuffer((capacity, _) => new TestArena(capacity)
        {
            OnCommit = ++created == 2 ? () =>
            {
                copying.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            } : null
        }) { MaxDurationTicks = 10 * Second };
        try
        {
            buffer.Allocate(1_000_000, 10, "test");
            buffer.Add(Frame(1));
            using var old = buffer.PinReplay(Second, long.MaxValue, out long first);
            var resize = Task.Run(() => buffer.Resize(8_000_000, 10, "test", keepReaders: true));
            try
            {
                Assert.True(copying.Wait(TimeSpan.FromSeconds(5)));
                await Task.Run(() => buffer.Add(Frame(2))).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(2 * Second, buffer.LatestDts);
            }
            finally { resume.Set(); }
            Assert.True(await resize);
            using var current = buffer.PinReplay(2 * Second, long.MaxValue, out long second);
            Assert.Equal(new byte[] { 1, 2 }, current.Select(f => f.Span[0]));
            Assert.Equal(1, Assert.Single(old).Span[0]);
            buffer.ReleaseSnapshot(first);
            buffer.ReleaseSnapshot(second);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Retired_arena_keeps_only_the_chunks_touched_by_each_snapshot()
    {
        var arenas = new List<NativeArenaStorage>();
        var buffer = new ReplayVideoBuffer((capacity, _) =>
        {
            var arena = new NativeArenaStorage(capacity);
            arenas.Add(arena);
            return arena;
        }) { MaxDurationTicks = 30 * Second };
        try
        {
            buffer.Allocate(10_000_000, 30);
            var data = new byte[ArenaStorage.ChunkBytes];
            for (int i = 0; i < 5; i++)
            {
                data[0] = (byte)i;
                buffer.Add(new EncodedFrame(data, 0, data.Length, i * Second, Second, true));
            }
            using var first = buffer.PinReplay(Second, 0, out long a);
            using var last = buffer.PinReplay(Second, long.MaxValue, out long b);
            buffer.Clear();
            Assert.True(SpinWait.SpinUntil(() => arenas[0].ResidentChunks == 2, 3000));
            Assert.Equal(0, Assert.Single(first).Span[0]);
            first.Dispose();
            buffer.ReleaseSnapshot(a);
            Assert.Equal(1, arenas[0].ResidentChunks);
            Assert.Equal(4, Assert.Single(last).Span[0]);
            last.Dispose();
            buffer.ReleaseSnapshot(b);
            Assert.Equal(0, arenas[0].ResidentChunks);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Failed_copy_releases_only_the_candidate_and_leaves_the_original_writable()
    {
        var arenas = new List<TestArena>();
        var buffer = new ReplayVideoBuffer((capacity, _) =>
        {
            var arena = new TestArena(capacity) { FailOn = arenas.Count == 1 ? 2 : 0 };
            // Дополнительная ссылка отличает двойной Release от единственного.
            if (arenas.Count == 1) arena.AddRef();
            arenas.Add(arena);
            return arena;
        }) { MaxDurationTicks = 10 * Second };
        try
        {
            buffer.Allocate(1_000_000, 10, "test");
            buffer.Add(Frame(1));
            buffer.Add(Frame(2));
            var before = buffer.GetMemoryStats();
            Assert.Throws<OutOfMemoryException>(() => buffer.Resize(8_000_000, 10, "test"));
            Assert.Equal(0, arenas[1].Frees);
            arenas[1].Release();
            Assert.Equal(1, arenas[1].Frees);
            Assert.Equal(0, arenas[0].Frees);
            Assert.Equal(before, buffer.GetMemoryStats());

            buffer.Add(Frame(3));
            Assert.True(buffer.Resize(8_000_000, 10, "test"));
            Assert.Equal(1, arenas[0].Frees);
            using var snapshot = buffer.PinReplay(10 * Second, long.MaxValue, out long token);
            Assert.Equal(new byte[] { 1, 2, 3 }, snapshot.Select(f => f.Span[0]));
            buffer.ReleaseSnapshot(token);
        }
        finally { buffer.Release(); }
        Assert.All(arenas, arena => Assert.Equal(1, arena.Frees));
    }

    [Fact]
    public void Snapshot_taken_during_allocation_rejects_resize_without_leaking_or_invalidating_it()
    {
        var arenas = new List<TestArena>();
        VideoSnapshot? snapshot = null;
        long token = 0;
        ReplayVideoBuffer buffer = null!;
        buffer = new ReplayVideoBuffer((capacity, _) =>
        {
            if (arenas.Count == 1) snapshot = buffer.PinReplay(10 * Second, long.MaxValue, out token);
            var arena = new TestArena(capacity);
            arenas.Add(arena);
            return arena;
        }) { MaxDurationTicks = 10 * Second };
        try
        {
            buffer.Allocate(1_000_000, 10, "test");
            buffer.Add(Frame(1));
            Assert.False(buffer.Resize(8_000_000, 10, "test"));
            Assert.Equal(1, arenas[1].Frees);
            Assert.Equal(0, arenas[0].Frees);
            Assert.Equal(1, Assert.Single(snapshot!).Span[0]);
        }
        finally
        {
            snapshot?.Dispose();
            buffer.ReleaseSnapshot(token);
            buffer.Release();
        }
        Assert.All(arenas, arena => Assert.Equal(1, arena.Frees));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_keyframe_requests_are_bounded_and_a_real_key_restores_saving(bool respond)
    {
        var buffer = new ReplayVideoBuffer((capacity, _) => new TestArena(capacity))
            { MaxDurationTicks = 15 * Second };
        int requests = 0;
        bool requested = false;
        buffer.KeyframeNeeded += () => { requests++; requested = true; };
        try
        {
            buffer.Allocate(1_000_000, 15, "test");
            for (int i = 0; i < 3600; i++)
            {
                bool key = i == 0 || respond && requested;
                requested = false;
                buffer.Add(new EncodedFrame([1], 0, 1, i * Second / 60, Second / 60, key));
                if (i is 1799 or 3599)
                {
                    Assert.InRange(requests, 1, i / 600);
                    using var snapshot = buffer.PinReplay(15 * Second, long.MaxValue, out long token);
                    try
                    {
                        if (respond)
                        {
                            Assert.NotEmpty(snapshot);
                            Assert.True(snapshot[0].IsKeyframe);
                        }
                        else
                        {
                            Assert.Empty(snapshot);
                            Assert.Equal(0, buffer.TotalBytes);
                        }
                    }
                    finally { buffer.ReleaseSnapshot(token); }
                }
            }
            Assert.InRange(requests, 4, 5);
            // Обычный GOP больше не вызывает просьб, снимок снова начинается с IDR.
            int before = requests;
            for (int i = 60; i <= 76; i++)
                buffer.Add(new EncodedFrame([(byte)i], 0, 1, i * Second, Second, i % 2 == 0));
            Assert.Equal(before, requests);
            using var next = buffer.PinReplay(15 * Second, long.MaxValue, out long id);
            Assert.True(next[0].IsKeyframe);
            Assert.Equal(62 * Second, next[0].DtsTicks); // [62, 77), включая последний кадр
            buffer.ReleaseSnapshot(id);
        }
        finally { buffer.Release(); }
    }

    [Theory]
    [InlineData("start")]
    [InlineData("take")]
    public void Empty_buffer_retries_a_missing_keyframe_after_ten_seconds_of_new_input(string mode)
    {
        var buffer = new ReplayVideoBuffer((capacity, _) => new TestArena(capacity))
            { MaxDurationTicks = 15 * Second };
        int requests = 0;
        buffer.KeyframeNeeded += () => requests++;
        try
        {
            buffer.Allocate(1_000_000, 15, "test");
            if (mode != "start")
            {
                buffer.Add(new EncodedFrame([1], 0, 1, 200 * Second, Second, true));
                using var snapshot = buffer.TakeSnapshot(Second, out long token);
                buffer.ReleaseSnapshot(token);
            }
            int initial = requests;
            for (int i = 0; i < 21; i++)
            {
                buffer.Add(new EncodedFrame([1], 0, 1, (201 + i) * Second, Second, false));
                Assert.Equal(initial + i / 10, requests);
                Assert.Equal(0, buffer.TotalBytes);
            }
            buffer.Add(new EncodedFrame([2], 0, 1, 222 * Second, Second, true));
            Assert.Equal(1, buffer.TotalBytes);
        }
        finally { buffer.Release(); }
    }

    // Кадры теста однобайтные, реальных файлов, фоновой подготовки и Win32 здесь нет.
    private sealed class TestArena(long capacity) : ArenaStorage(capacity)
    {
        private readonly byte[] _data = GC.AllocateArray<byte>(4096, pinned: true);
        private int _calls;
        internal int FailOn { get; init; }
        internal Action? OnCommit { get; init; }
        internal int Frees { get; private set; }
        public override IntPtr Base => Marshal.UnsafeAddrOfPinnedArrayElement(_data, 0);
        public override int ResidentChunks => 1;
        public override bool OnDisk => true;
        public override void EnsureChunk(int index)
        {
            Assert.Equal(0, index);
            OnCommit?.Invoke();
            if (++_calls == FailOn) throw new OutOfMemoryException("Injected commit failure");
        }
        public override void Prepare(int index) { }
        public override void ReleaseChunk(int index) { }
        protected override void Free() => Frees++;
    }
}
