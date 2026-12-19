using System.Runtime.InteropServices;
using Aura.Core.Buffering;
using Aura.Core.Engine;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplayResizeTests
{
    private const long Second = TimeSpan.TicksPerSecond;

    [Fact]
    public void Availability_requires_a_decodable_start_and_excludes_bytes_held_by_saved_clips()
    {
        var buffer = new ReplayVideoBuffer((capacity, _) => new TestArena(capacity)) { MaxDurationTicks = 10 * Second };
        ReplayAvailability Current(bool format) => ReplayAvailability.From(buffer.CurrentWindow, format, 30);
        try
        {
            buffer.Allocate(1_000_000, 10, "test");
            buffer.Add(Frame(0)); // Not a key
            Assert.True(Current(true).WaitingForKey);
            Assert.False(Current(true).CanSave(30));
            buffer.Add(Frame(1));
            Assert.False(Current(false).CanSave(30));
            Assert.True(Current(true).CanSave(30));
            Assert.Equal(TimeSpan.Zero, Current(true).Available);
            buffer.Add(Frame(2));
            Assert.Equal(TimeSpan.FromSeconds(1), Current(true).Available);
            Assert.Equal(TimeSpan.FromSeconds(10), Current(true).Limit);
            using var saved = buffer.PinReplay(Second, long.MaxValue, out long token);
            try
            {
                buffer.CommitReplay(token);
                Assert.True(buffer.TotalBytes > 0);
                Assert.False(Current(true).CanSave(30));
                Assert.Equal(2, saved.Count);
            }
            finally { buffer.ReleaseSnapshot(token); }
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void A_rescued_part_has_its_own_time_window_and_is_not_added_to_the_timeline()
    {
        var ring = new ReplayVideoBuffer.Window(12 * Second, 15 * Second, true, false, true);
        var both = ReplayAvailability.From(ring, true, 60, 27, 31 * Second);
        Assert.Equal(TimeSpan.FromSeconds(12), both.Available);
        Assert.True(both.OnDisk);
        Assert.True(both.IncludesEarlier(60));
        Assert.False(both.IncludesEarlier(30));
        Assert.True(both.CanSave(30));
        var only = ReplayAvailability.From(default, false, 60, 27, 31 * Second);
        Assert.True(only.CanSave(60));
        Assert.False(only.CanSave(30));
        Assert.Equal(TimeSpan.Zero, only.Available);
        Assert.True((only with { EarlierAge = 60 * Second }).CanSave(60));
        Assert.False((only with { EarlierAge = 60 * Second + 1 }).CanSave(60));
    }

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
            Assert.Equal(60 * Second, next[0].DtsTicks);
            buffer.ReleaseSnapshot(id);
        }
        finally { buffer.Release(); }
    }

    [Theory]
    [InlineData("start")]
    [InlineData("commit")]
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
                long token;
                using var snapshot = mode == "take" ? buffer.TakeSnapshot(Second, out token) :
                    buffer.PinReplay(Second, long.MaxValue, out token);
                if (mode == "commit") buffer.CommitReplay(token);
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
