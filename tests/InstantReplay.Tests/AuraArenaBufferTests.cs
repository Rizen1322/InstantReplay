using Aura.Core.Buffering;
using System.Reflection;
using Xunit;

namespace InstantReplay.Tests;

/// <summary>
/// Кадры лежат вплотную в арене с размером блока <see cref="ArenaStorage.ChunkBytes"/>.
/// Проверяем стык блоков, переход через конец кольца и сохранность снимка,
/// пока буфер принимает следующие кадры.
/// </summary>
public class AuraArenaBufferTests
{
    private const long Second = 10_000_000; // 100-нс тики
    private const long Megabit = 1_000_000;

    /// <summary>Кадр заданной длины, заполненный узнаваемым узором от seed.</summary>
    private static EncodedFrame Frame(long ptsTicks, bool keyframe, int length, byte seed)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(seed + i);
        return new EncodedFrame(data, 0, length, ptsTicks, Second / 60, keyframe);
    }

    private static void AssertPattern(BufferedFrame frame, byte seed)
    {
        var span = frame.Span;
        for (int i = 0; i < frame.Length; i++)
            Assert.Equal((byte)(seed + i), span[i]);
    }

    private static ReplayVideoBuffer Make(int seconds, long bitrateBps)
    {
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = seconds * Second };
        buffer.Allocate(bitrateBps, seconds);
        return buffer;
    }

    [Fact]
    public void User_save_discards_history_but_keeps_queued_readers_and_new_keyframes()
    {
        var buffer = Make(10, Megabit);
        try
        {
            buffer.Add(Frame(Second, true, 100, 1));
            buffer.Add(Frame(2 * Second, true, 100, 2));
            using var queued = buffer.PinReplay(long.MaxValue, long.MaxValue, out long reader);
            long generation = buffer.Timeline.Generation;
            buffer.Add(Frame(3 * Second, false, 100, 3));
            buffer.Add(Frame(4 * Second, true, 100, 4));
            buffer.Add(Frame(5 * Second, false, 100, 5));
            buffer.DiscardThrough(2 * Second);
            buffer.DiscardThrough(Second);
            Assert.Equal(generation + 1, buffer.Timeline.Generation);
            Assert.Equal(Second, buffer.BufferedDurationTicks);
            using var next = buffer.PinReplay(long.MaxValue, long.MaxValue, out long newer);
            Assert.Equal(2, next.Count);
            AssertPattern(next[0], 4);
            AssertPattern(queued[0], 1);
            buffer.ReleaseSnapshot(reader);
            Assert.Equal(200, buffer.TotalBytes);
            buffer.ReleaseSnapshot(newer);
            buffer.DiscardThrough(5 * Second);
            Assert.Null(buffer.LatestDts);
            Assert.Equal(0, buffer.TotalBytes);
            buffer.Add(Frame(6 * Second, false, 100, 6));
            Assert.Null(buffer.LatestDts);
            buffer.Add(Frame(7 * Second, true, 100, 7));
            Assert.Equal(7 * Second, buffer.LatestDts);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Published_and_failed_short_clips_both_preserve_replay_history()
    {
        var buffer = Make(10, Megabit);
        buffer.Add(Frame(Second, true, 100, 1));
        buffer.Add(Frame(3 * Second, true, 100, 2));
        buffer.Add(Frame(4 * Second, false, 100, 3));
        using var failed = buffer.PinReplay(Second, long.MaxValue, out long a);
        buffer.ReleaseSnapshot(a);
        Assert.Equal(3 * Second, buffer.BufferedDurationTicks);
        using var saved = buffer.PinReplay(Second, long.MaxValue, out long b);
        Assert.Equal(2, saved.Count);
        buffer.CommitReplay(b);
        Assert.Equal(3 * Second, buffer.BufferedDurationTicks);
        Assert.Equal(4 * Second, buffer.LatestDts);
        buffer.ReleaseSnapshot(b);
        Assert.Equal(300, buffer.TotalBytes);
        buffer.Add(Frame(5 * Second, false, 100, 4));
        Assert.Equal(5 * Second, buffer.LatestDts);
        buffer.Release();
    }

    [Fact]
    public void Quick_save_uses_end_of_last_frame_and_preserves_a_second_longer_save()
    {
        var buffer = Make(10, Megabit);
        try
        {
            for (int i = 0; i < 480; i++)
                buffer.Add(Frame(i * Second / 60, i % 60 == 0, 100, (byte)i));
            var timeline = buffer.Timeline;
            using var shortClip = buffer.PinReplay(2 * Second, long.MaxValue, out long first);
            Assert.Equal(120, shortClip.Count);
            Assert.Equal(6 * Second, shortClip[0].PtsTicks);
            buffer.CommitReplay(first);
            Assert.Equal(timeline, buffer.Timeline);
            using var whole = buffer.PinReplay(8 * Second, long.MaxValue, out long second);
            Assert.Equal(480, whole.Count);
            buffer.ReleaseSnapshot(second);
            buffer.Clear();
            Assert.NotEqual(timeline.Generation, buffer.Timeline.Generation);
            Assert.Equal(long.MinValue, buffer.Timeline.LatestDts);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Published_clip_keeps_new_GOP_and_protects_queued_snapshots()
    {
        var buffer = Make(10, Megabit);
        buffer.Add(Frame(Second, true, 100, 1));
        using var first = buffer.PinReplay(10 * Second, long.MaxValue, out long a);
        buffer.Add(Frame(2 * Second, false, 100, 2));
        buffer.Add(Frame(3 * Second, true, 100, 3));
        using var queued = buffer.PinReplay(10 * Second, long.MaxValue, out long b);
        buffer.Add(Frame(4 * Second, false, 100, 4));
        buffer.CommitReplay(a);
        buffer.ReleaseSnapshot(a);
        Assert.Equal(3 * Second, buffer.BufferedDurationTicks);
        using var next = buffer.PinReplay(10 * Second, long.MaxValue, out long c);
        Assert.Equal(4, next.Count);
        AssertPattern(next[0], 1);
        AssertPattern(next[2], 3);
        AssertPattern(queued[0], 1);
        buffer.Add(Frame(5 * Second, true, 100, 5));
        buffer.CommitReplay(b);
        buffer.ReleaseSnapshot(b);
        buffer.ReleaseSnapshot(c);
        Assert.Equal(500, buffer.TotalBytes);
        Assert.Equal(5 * Second, buffer.LatestDts);
        buffer.Release();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Overlapping_replays_keep_press_time_and_survive_arena_change(bool reverse)
    {
        var buffer = Make(10, Megabit);
        buffer.Add(Frame(Second, true, 256, 1));
        var pressed = buffer.LatestDts!.Value;
        buffer.Add(Frame(2 * Second, false, 256, 2));
        using var first = buffer.PinReplay(10 * Second, pressed, out long a);
        using var next = buffer.PinReplay(10 * Second, long.MaxValue, out long b);
        Assert.Single(first);
        Assert.Equal(2, next.Count);
        Assert.Equal(first[0].Data, next[0].Data);
        buffer.ReleaseSnapshot(reverse ? b : a);
        Assert.True(buffer.GetMemoryStats().SnapshotBytes > 0);
        buffer.ReleaseSnapshot(reverse ? a : b);
        Assert.Equal(0, buffer.GetMemoryStats().SnapshotBytes);
        Assert.Equal(512, buffer.TotalBytes);
        using var old = buffer.PinReplay(Second, long.MaxValue, out long c);
        buffer.Clear();
        buffer.Add(Frame(3 * Second, true, 100, 3));
        using var current = buffer.PinReplay(Second, long.MaxValue, out long d);
        buffer.CommitReplay(c);
        buffer.ReleaseSnapshot(c);
        Assert.Equal(3 * Second, buffer.LatestDts);
        AssertPattern(old[0], 1);
        Assert.Equal(100, buffer.GetMemoryStats().SnapshotBytes);
        buffer.ReleaseSnapshot(d);
        buffer.Release();
    }

    [Fact]
    public void РасчётДлиныНеОбещаетБольшеЧемВмещаетАрена()
    {
        const long bitrate = 80 * Megabit;
        int maximumSeconds = ReplayVideoBuffer.MaximumDurationSeconds(bitrate);
        long capacity = ReplayVideoBuffer.AllocatedCapacityBytes(bitrate, maximumSeconds);

        Assert.InRange(capacity, 1, ReplayVideoBuffer.MaximumCapacityBytes);
        Assert.True(ReplayVideoBuffer.RequiredCapacityBytes(bitrate, maximumSeconds)
                    <= ReplayVideoBuffer.MaximumCapacityBytes);
        Assert.True(ReplayVideoBuffer.RequiredCapacityBytes(bitrate, maximumSeconds + 1)
                    > ReplayVideoBuffer.MaximumCapacityBytes);
    }

    [Fact]
    public void Snapshot_returns_exactly_what_was_written()
    {
        var buffer = Make(seconds: 5, bitrateBps: 40 * Megabit);
        for (int i = 0; i < 60; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i == 0, length: 1000 + i, seed: (byte)i));

        var snapshot = buffer.TakeSnapshot(5 * Second, out _);

        Assert.Equal(60, snapshot.Count);
        for (int i = 0; i < snapshot.Count; i++)
        {
            Assert.Equal(1000 + i, snapshot[i].Length);
            AssertPattern(snapshot[i], (byte)i);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void Frame_start_before_on_or_after_the_actual_chunk_boundary(int delta)
    {
        var buffer = Make(10, Megabit);
        try
        {
            int half = ArenaStorage.ChunkBytes / 2;
            buffer.Add(Frame(0, true, half, 1));
            buffer.Add(Frame(Second, false, half + delta, 2));
            buffer.Add(Frame(Second * 2, false, 1024, 3));
            using var snapshot = buffer.PinReplay(long.MaxValue, long.MaxValue, out long token);
            Assert.Equal(3, snapshot.Count);
            Assert.Equal(ArenaStorage.ChunkBytes + delta, snapshot[2].Data - snapshot[0].Data);
            Assert.Equal((byte)(2 + snapshot[1].Length - 1), snapshot[1].Span[^1]);
            AssertPattern(snapshot[2], 3);
            buffer.ReleaseSnapshot(token);
        }
        finally { buffer.Release(); }
    }

    [Fact]
    public void Frames_survive_block_boundaries_and_wraparound()
    {
        // Пишем больше полной ёмкости. Отключаем вытеснение по времени,
        // чтобы проверить только границы блоков и оборот кольца.
        var buffer = new ReplayVideoBuffer();
        buffer.Allocate(50 * Megabit, seconds: 1);
        buffer.MaxDurationTicks = 3600 * Second;
        Assert.Equal(0, buffer.CapacityBytes % ArenaStorage.ChunkBytes);

        const int frameSize = 200 * 1024;
        int frames = checked((int)(buffer.CapacityBytes / frameSize) + 180);
        for (int i = 0; i < frames; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, frameSize, (byte)i));

        using var snapshot = buffer.TakeSnapshot(long.MaxValue, out _);
        buffer.Release();
        Assert.NotEmpty(snapshot);
        // Кадры в снимке идут подряд и каждый обязан совпасть со своим узором:
        // если бы кадр лёг на стык блоков или затёр соседа, узор бы разъехался.
        int first = frames - snapshot.Count;
        for (int i = 0; i < snapshot.Count; i++)
        {
            Assert.Equal(frameSize, snapshot[i].Length);
            AssertPattern(snapshot[i], (byte)(first + i));
        }
    }

    [Fact]
    public void Used_memory_never_exceeds_arena()
    {
        var buffer = Make(seconds: 10, bitrateBps: 40 * Megabit);
        long capacity = buffer.CapacityBytes;

        for (int i = 0; i < 60 * 600; i++) // десять минут кадров в буфер на десять секунд
        {
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, length: 80_000, seed: (byte)i));
            Assert.True(buffer.TotalBytes <= capacity,
                $"занято {buffer.TotalBytes} при ёмкости {capacity}");
        }
    }

    [Fact]
    public void Buffer_keeps_requested_duration_and_starts_with_keyframe()
    {
        var buffer = Make(seconds: 10, bitrateBps: 40 * Megabit);
        for (int i = 0; i < 60 * 60; i++) // минута кадров
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, length: 80_000, seed: (byte)i));

        Assert.True(buffer.BufferedDurationTicks >= 10 * Second,
            $"в буфере {buffer.BufferedDurationTicks / (double)Second:F1} с вместо 10");

        var snapshot = buffer.TakeSnapshot(10 * Second, out _);
        Assert.True(snapshot[0].IsKeyframe, "клип обязан начинаться с ключевого кадра");
    }

    [Fact]
    public void Repeated_saves_keep_byte_accounting_sane()
    {
        // Учёт занятых байтов ломался тихо: ReleaseSnapshot вычитал байты снимка,
        // хотя его кадры остаются в списке и учтены там же. Каждое сохранение уводило
        // счётчик всё дальше в минус — в логе это выглядело как «буфер видео -88 МБ».
        var buffer = Make(seconds: 5, bitrateBps: 20 * Megabit);

        for (int save = 0; save < 5; save++)
        {
            for (int i = 0; i < 60 * 6; i++)
                buffer.Add(Frame((save * 1000 + i) * (Second / 60),
                                 keyframe: i % 60 == 0, length: 30_000, seed: (byte)i));

            var snapshot = buffer.TakeSnapshot(3 * Second, out long token);
            buffer.ReleaseSnapshot(token);

            Assert.True(buffer.TotalBytes >= 0,
                $"после {save + 1}-го сохранения учёт байтов ушёл в минус: {buffer.TotalBytes}");
        }
    }

    [Fact]
    public void Saving_replay_resets_live_timeline_but_keeps_snapshot_readable()
    {
        var buffer = Make(seconds: 10, bitrateBps: 20 * Megabit);
        for (int i = 0; i < 60 * 20; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, length: 40_000, seed: (byte)i));

        var first = buffer.TakeSnapshot(10 * Second, out long token);
        Assert.NotEmpty(first);
        Assert.Equal(0, buffer.BufferedDurationTicks);

        // Снимок обязан пережить логический сброс: писатель читает эти байты в фоне.
        int firstSeed = 60 * 20 - first.Count;
        for (int i = 0; i < first.Count; i++)
            AssertPattern(first[i], (byte)(firstSeed + i));

        buffer.ReleaseSnapshot(token);
        Assert.Equal(0, buffer.TotalBytes);
    }

    [Fact]
    public void Writing_after_snapshot_does_not_touch_snapshot_data()
    {
        // Главный инвариант: пока снимок не отпущен, его кадры остаются в арене
        // нетронутыми, а запись идёт в свободную часть. Если бы буфер их затёр,
        // клип портился бы прямо во время записи файла.
        var buffer = Make(seconds: 2, bitrateBps: 10 * Megabit);
        for (int i = 0; i < 120; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, length: 50_000, seed: (byte)i));

        var snapshot = buffer.TakeSnapshot(2 * Second, out long token);
        Assert.NotEmpty(snapshot);

        // Заливаем буфер заново с большим избытком: арена обязана защитить снимок
        // даже когда свободное место кончилось (лишние кадры просто не примутся).
        for (int i = 0; i < 5000; i++)
            buffer.Add(Frame((200 + i) * (Second / 60), keyframe: i % 120 == 0, length: 50_000, seed: 0xFF));

        int first = 120 - snapshot.Count;
        for (int i = 0; i < snapshot.Count; i++)
            AssertPattern(snapshot[i], (byte)(first + i));

        // Снимок отпущен — его байты сразу уходят из учёта, остаются только кадры,
        // накопленные уже после сохранения.
        buffer.ReleaseSnapshot(token);

        for (int i = 0; i < 600; i++)
            buffer.Add(Frame((6000 + i) * (Second / 60), keyframe: i % 120 == 0, length: 50_000, seed: 0x11));

        Assert.True(buffer.TotalBytes >= 0, $"учёт байтов ушёл в минус: {buffer.TotalBytes}");
        Assert.True(buffer.TotalBytes <= buffer.CapacityBytes, "кольцо переросло арену");

        buffer.ReleaseSnapshot(token);            // повторный возврат ничего не делает
        buffer.ReleaseSnapshot(token + 999);      // чужой токен тоже
        Assert.True(buffer.TotalBytes >= 0);
    }

    [Fact]
    public void Snapshot_does_not_allocate_second_arena()
    {
        // Ради этого всё и затевалось: сохранение не должно удваивать память.
        // Ёмкость арены обязана остаться прежней, а занято — не больше ёмкости.
        var buffer = Make(seconds: 3, bitrateBps: 20 * Megabit);
        long capacity = buffer.CapacityBytes;

        for (int i = 0; i < 60 * 30; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, length: 40_000, seed: (byte)i));

        var snapshot = buffer.TakeSnapshot(3 * Second, out long token);
        Assert.NotEmpty(snapshot);
        Assert.Equal(capacity, buffer.CapacityBytes);

        for (int i = 0; i < 600; i++)
        {
            buffer.Add(Frame((60 * 30 + i) * (Second / 60), keyframe: i % 120 == 0, length: 40_000, seed: 1));
            Assert.True(buffer.TotalBytes <= capacity);
        }

        Assert.Equal(capacity, buffer.CapacityBytes);
        buffer.ReleaseSnapshot(token);
        Assert.True(buffer.TotalBytes <= capacity);
    }

    [Fact]
    public void Completed_save_returns_empty_blocks_to_the_system()
    {
        // Арена вне кучи .NET: блок, в котором не осталось живых кадров, отдаётся
        // системе сразу. После сохранения физически занято не больше, чем нужно
        // под кадры нового повтора плюс блок, который готовится впрок.
        var buffer = Make(seconds: 3, bitrateBps: 20 * Megabit);

        for (int i = 0; i < 108; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 60 == 0,
                             length: 1024 * 1024, seed: (byte)i));

        using var snapshot = buffer.TakeSnapshot(3 * Second, out long token);
        Assert.NotEmpty(snapshot.Frames);

        buffer.Add(Frame(2 * Second, keyframe: true, length: 1024 * 1024, seed: 0xA5));
        buffer.ReleaseSnapshot(token);

        long chunk = ArenaStorage.ChunkBytes;
        Assert.True(buffer.ResidentBytes <= buffer.TotalBytes + 3 * chunk,
            $"после сохранения занято {buffer.ResidentBytes >> 20} МБ при {buffer.TotalBytes >> 20} МБ данных");
    }

    [Fact]
    public void Lost_frame_waits_for_next_keyframe_and_asks_for_it()
    {
        // Кадр не влез — следующие P-кадры ссылаются на него. Буфер не принимает
        // ничего до ключевого кадра и просит его у энкодера.
        var buffer = Make(seconds: 2, bitrateBps: 10 * Megabit);
        int asked = 0;
        buffer.KeyframeNeeded += () => asked++;

        buffer.Add(Frame(0, keyframe: true, length: 1000, seed: 1));
        buffer.Add(Frame(Second / 60, keyframe: false, length: 1000, seed: 2));
        long before = buffer.TotalBytes;

        buffer.Add(Frame(2 * Second / 60, keyframe: false, length: (int)(buffer.CapacityBytes / 2), seed: 3));
        Assert.Equal(1, asked);
        buffer.Add(Frame(3 * Second / 60, keyframe: false, length: 1000, seed: 4));
        Assert.Equal(before, buffer.TotalBytes);          // P-кадр после потери не принят

        buffer.Add(Frame(4 * Second / 60, keyframe: true, length: 1000, seed: 5));
        Assert.Equal(before + 1000, buffer.TotalBytes);   // ключевой принят, поток восстановлен
    }

    [Fact]
    public void Snapshot_asks_for_keyframe_so_next_replay_starts_at_once()
    {
        var buffer = Make(seconds: 2, bitrateBps: 10 * Megabit);
        int asked = 0;
        buffer.KeyframeNeeded += () => asked++;
        buffer.Add(Frame(0, keyframe: true, length: 1000, seed: 1));
        using var snapshot = buffer.TakeSnapshot(2 * Second, out _);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void Resize_keeps_buffered_frames()
    {
        var buffer = Make(seconds: 5, bitrateBps: 20 * Megabit);
        for (int i = 0; i < 300; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 60 == 0, length: 30_000, seed: (byte)i));
        long duration = buffer.BufferedDurationTicks;

        Assert.True(buffer.Resize(20 * Megabit, seconds: 60, diskDirectory: null));
        buffer.MaxDurationTicks = 60 * Second;
        Assert.Equal(duration, buffer.BufferedDurationTicks);

        using var snapshot = buffer.TakeSnapshot(60 * Second, out _);
        Assert.Equal(300, snapshot.Count);
        for (int i = 0; i < snapshot.Count; i++) AssertPattern(snapshot[i], (byte)i);
    }

    [Fact]
    public void Disk_backed_arena_round_trips_frames()
    {
        string dir = Path.Combine(Path.GetTempPath(), "aura-buffer-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var buffer = new ReplayVideoBuffer { MaxDurationTicks = 5 * Second };
            buffer.Allocate(20 * Megabit, 5, dir);
            Assert.True(buffer.OnDisk);
            for (int i = 0; i < 300; i++)
                buffer.Add(Frame(i * (Second / 60), keyframe: i % 60 == 0, length: 50_000, seed: (byte)i));
            using var snapshot = buffer.TakeSnapshot(5 * Second, out long token);
            int first = 300 - snapshot.Count;
            for (int i = 0; i < snapshot.Count; i++) AssertPattern(snapshot[i], (byte)(first + i));
            buffer.ReleaseSnapshot(token);
            buffer.Release();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Disk_arena_reserves_space_up_front_without_writing_zeros()
    {
        // Место под буфер на диске занимается сразу: иначе заполнившийся диск
        // обернулся бы потерей страниц и падением на чтении при сохранении.
        string dir = Path.Combine(Path.GetTempPath(), "aura-buffer-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            const long capacity = 2L << 30;
            long? before = Aura.Core.Storage.DiskSpace.FreeBytes(Path.GetTempPath());
            if (before is null || before < capacity * 2) return;   // места под проверку нет

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var storage = new FileArenaStorage(dir, capacity);
            long elapsed = sw.ElapsedMilliseconds;
            long? after = Aura.Core.Storage.DiskSpace.FreeBytes(Path.GetTempPath());
            storage.Release();

            Assert.True(elapsed < 2000, $"создание заняло {elapsed} мс — похоже, файл заполнялся нулями");
            Assert.True(before - after > capacity / 2, "место под буфер не занято заранее");
            Assert.Empty(Directory.EnumerateFiles(dir));        // DELETE_ON_CLOSE
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Clear_releases_arena_and_buffer_still_works()
    {
        var buffer = Make(seconds: 5, bitrateBps: 40 * Megabit);
        for (int i = 0; i < 300; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 120 == 0, length: 60_000, seed: (byte)i));
        Assert.True(buffer.TotalBytes > 0);

        buffer.Clear();
        Assert.Equal(0, buffer.TotalBytes);
        Assert.Equal(0, buffer.BufferedDurationTicks);

        // После очистки блоки выделяются заново — буфер обязан продолжить работать
        buffer.Add(Frame(0, keyframe: true, length: 60_000, seed: 7));
        Assert.Equal(60_000, buffer.TotalBytes);
        var snapshot = buffer.TakeSnapshot(5 * Second, out _);
        AssertPattern(Assert.Single(snapshot), 7);
    }

    [Fact]
    public void First_frame_must_be_keyframe()
    {
        var buffer = Make(seconds: 5, bitrateBps: 40 * Megabit);
        buffer.Add(Frame(0, keyframe: false, length: 1000, seed: 1));
        Assert.Equal(0, buffer.TotalBytes);

        buffer.Add(Frame(Second / 60, keyframe: true, length: 1000, seed: 2));
        Assert.Equal(1000, buffer.TotalBytes);
    }

    /// <summary>
    /// Сломанный GOP: энкодер выдал keyframe в начале и надолго замолчал, вытеснение
    /// по времени срезало голову посреди группы. Снимок обязан начаться с ключевого
    /// кадра, даже если ради этого клип выйдет короче заказанного.
    ///
    /// Раньше он начинался с первого попавшегося P-кадра: файл получался длиннее
    /// настройки, а плеер первые секунды показывал пустоту, пока не перемотаешь.
    /// </summary>
    [Fact]
    public void Snapshot_never_starts_on_non_keyframe()
    {
        var buffer = Make(seconds: 2, bitrateBps: 40 * Megabit);

        // Ключевые только в самом начале и на 19-й секунде — между ними 19 секунд
        // сплошных P-кадров. Ровно так ведёт себя просевший энкодер: GOP задан в
        // КАДРАХ, и на низком fps группа растягивается на десятки секунд.
        //
        // При лимите 2 с буфер выйдет за «лимит + страховка» и включит вытеснение
        // по времени — оно и срежет голову посреди группы, оставив первым P-кадр.
        const int keyframeAt = 60 * 19;
        for (int i = 0; i <= 60 * 20; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i == 0 || i == keyframeAt,
                             length: 1000, seed: (byte)i));

        var snapshot = buffer.TakeSnapshot(4 * Second, out _);

        Assert.NotEmpty(snapshot);
        Assert.True(snapshot[0].IsKeyframe, "снимок начался не с ключевого кадра");
    }

    /// <summary>
    /// «Обзор» обещает ровно столько, сколько сохранится: не больше настройки и
    /// считая от первого ключевого кадра, а не от первого попавшегося.
    /// </summary>
    [Fact]
    public void Buffered_duration_never_exceeds_the_limit()
    {
        var buffer = Make(seconds: 2, bitrateBps: 40 * Megabit);

        // Ключевые раз в 3 секунды — реже, чем длина буфера: именно так ведёт себя
        // просевший энкодер, и именно тут длительность раньше уезжала за настройку.
        for (int i = 0; i < 60 * 8; i++)
            buffer.Add(Frame(i * (Second / 60), keyframe: i % 180 == 0, length: 20_000, seed: (byte)i));

        Assert.True(buffer.BufferedDurationTicks <= 2 * Second,
            $"буфер обещает {buffer.BufferedDurationTicks / (double)Second:F1} с при лимите 2");
    }
}
