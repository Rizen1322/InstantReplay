using System.Runtime.InteropServices;
using Aura.Core.Buffering;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplayResizeTests
{
    private const long Second = TimeSpan.TicksPerSecond;

    private static EncodedFrame Frame(byte value) => new([value], 0, 1, value * Second, Second, value == 1);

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

    // Кадры теста однобайтные, реальных файлов, фоновой подготовки и Win32 здесь нет.
    private sealed class TestArena(long capacity) : ArenaStorage(capacity)
    {
        private readonly byte[] _data = GC.AllocateArray<byte>(16, pinned: true);
        private int _calls;
        internal int FailOn { get; init; }
        internal int Frees { get; private set; }
        public override IntPtr Base => Marshal.UnsafeAddrOfPinnedArrayElement(_data, 0);
        public override int ResidentChunks => 1;
        public override bool OnDisk => true;
        public override void EnsureChunk(int index)
        {
            Assert.Equal(0, index);
            if (++_calls == FailOn) throw new OutOfMemoryException("Injected commit failure");
        }
        public override void Prepare(int index) { }
        public override void ReleaseChunk(int index) { }
        protected override void Free() => Frees++;
    }
}
