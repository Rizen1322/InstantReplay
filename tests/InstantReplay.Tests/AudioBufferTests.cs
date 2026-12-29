using Aura.Core.Buffering;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Xunit;

namespace InstantReplay.Tests;

/// <summary>
/// Кольцо звука хранит готовые кадры AAC трёх дорожек. Проверяется то, от чего
/// зависит звук в клипе: запас по времени, копия при снимке, вытеснение, выбор
/// интервала и сохранение обеих сторон разрыва.
/// </summary>
public class AudioBufferTests
{
    [Fact]
    public void Repeated_saves_of_overlapping_aac_hold_only_unique_bytes_until_the_last_reader()
    {
        var budget = new SharedAudioBytes();
        var history = new AudioSnapshot([new AudioTrackSnapshot(AudioTrackKind.Game,
            [new byte[120], new byte[340], new byte[560]], 0)]);
        using var all = budget.Retain(history);
        using var tail = budget.Retain(history.Slice(Frame, Frame * 3));
        using var first = budget.Retain(history.Slice(0, Frame * 2));
        Assert.Equal(1020, budget.Total);
        all.Dispose();
        Assert.Equal(1020, budget.Total);
        first.Dispose();
        Assert.Equal(900, budget.Total);
        tail.Dispose();
        Assert.Equal(0, budget.Total);
    }

    [Fact]
    public void Allocation_is_not_evidence_a_microphone_started_when_the_new_encoder_failed()
    {
        var buffer = Make(10, true, false);
        buffer.NoteSourceChange(0);
        buffer.Add(AudioTrackKind.Game, [1], 0);
        buffer.SuspendSources(Frame);
        buffer.Resize(10, true, true);
        Assert.True(buffer.ExpectedIn(AudioTrackKind.Game, 0, Frame));
        Assert.False(buffer.ExpectedIn(AudioTrackKind.Game, Frame, Frame * 3));
        Assert.False(buffer.ExpectedIn(AudioTrackKind.Mic, 0, Frame * 3));
        buffer.NoteSourceChange(Frame * 3);
        Assert.False(buffer.ExpectedIn(AudioTrackKind.Mic, 0, Frame * 3));
        Assert.True(buffer.ExpectedIn(AudioTrackKind.Mic, Frame * 3, Frame * 4));
    }
    [Fact]
    public void Every_enabled_combination_has_a_track_and_never_switches_a_device_on()
    {
        foreach (var mode in Enum.GetValues<AudioTrackMode>())
        foreach (bool game in new[] { false, true })
        foreach (bool mic in new[] { false, true })
        {
            var s = new AppSettings { TrackMode = mode, CaptureGameAudio = game, CaptureMicrophone = mic };
            s.Normalize();
            Assert.Equal(game, s.CaptureGameAudio);
            Assert.Equal(mic, s.CaptureMicrophone);
            Assert.False(s.Audio.Conflict);
            var selected = ReplaySaver.TracksFor(s.TrackMode, game, mic);
            Assert.Equal(game || mic, selected.Count > 0);
            if (mode == AudioTrackMode.Mixed && (game || mic)) Assert.Equal([AudioTrackKind.Mixed], selected);
            if (!game) Assert.DoesNotContain(AudioTrackKind.Game, selected);
            if (!mic) Assert.DoesNotContain(AudioTrackKind.Mic, selected);
        }
    }

    [Fact]
    public void Stereo_history_survives_both_directions_of_a_microphone_switch()
    {
        var buffer = new ReplayAudioBuffer { MaxDurationTicks = 10 * Second };
        buffer.Allocate(10, true, false, stableMix: true);
        buffer.NoteSourceChange(0);
        for (int i = 0; i < 300; i++)
        {
            bool mic = i is >= 100 and < 200;
            if (i is 100 or 200)
            {
                buffer.Resize(10, true, mic, stableMix: true);
                buffer.NoteSourceChange(i * Frame);
            }
            buffer.Add(AudioTrackKind.Game, [1], i * Frame);
            if (mic) buffer.Add(AudioTrackKind.Mic, [3], i * Frame);
            buffer.Add(AudioTrackKind.Mixed, [mic ? (byte)2 : (byte)1], i * Frame);
        }
        var audio = buffer.Snapshot(0, Frame * 300);
        var mixed = audio[AudioTrackKind.Mixed]!;
        Assert.Equal(300, mixed.Frames.Count);
        Assert.Equal(0, mixed.FirstPtsTicks);
        Assert.Equal(1, mixed.Frames[99][0]);
        Assert.Equal(2, mixed.Frames[100][0]);
        Assert.Equal(2, mixed.Frames[199][0]);
        Assert.Equal(1, mixed.Frames[200][0]);
        Assert.All(audio[AudioTrackKind.Game]!.Frames, frame => Assert.Equal(1, frame[0]));
        var voice = audio[AudioTrackKind.Mic]!;
        Assert.Equal(100, voice.Frames.Count);
        Assert.Equal(100 * Frame, voice.ExpectedStartTicks);
        Assert.Equal(200 * Frame, voice.ExpectedEndTicks);
        Assert.False(buffer.ExpectedIn(AudioTrackKind.Mic, Frame * 201, Frame * 300));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void First_mixed_save_uses_the_same_start_for_inherited_game_packets_and_coverage(bool enableMic)
    {
        var buffer = Make(30, true, false);
        long oneRing = buffer.CapacityBytes;
        buffer.NoteSourceChange(0);
        const long split = 100 * Frame;
        for (int i = 0; i < 100; ++i) buffer.Add(AudioTrackKind.Game, [1], i * Frame);
        buffer.SuspendSources(split);
        buffer.Resize(30, true, enableMic, stableMix: true);
        Assert.True(buffer.ExpectedIn(AudioTrackKind.Mixed, 0, split));
        Assert.False(buffer.ExpectedIn(AudioTrackKind.Mixed, split, 2 * split));
        if (!enableMic) Assert.Equal(oneRing, buffer.CapacityBytes);
        buffer.NoteSourceChange(split);
        for (int i = 100; i < 200; ++i)
        {
            buffer.Add(AudioTrackKind.Game, [1], i * Frame);
            if (enableMic) buffer.Add(AudioTrackKind.Mic, [3], i * Frame);
            buffer.Add(AudioTrackKind.Mixed, [enableMic ? (byte)2 : (byte)1], i * Frame);
        }

        var clip = buffer.SnapshotForClip(0, 2 * split, null, [AudioTrackKind.Mixed, AudioTrackKind.Game]);
        var mixed = clip[AudioTrackKind.Mixed]!;
        Assert.Equal(0, mixed.FirstPtsTicks);
        Assert.Equal(mixed.FirstPtsTicks, mixed.ExpectedStartTicks);
        Assert.Equal(2 * split, mixed.ExpectedEndTicks);
        Assert.Equal(200, mixed.Frames.Count);
        double duration = 2 * split / (double)Second;
        var actual = new PresentationInterval(mixed.FirstPtsTicks / (double)Second,
            mixed.FirstPtsTicks / (double)Second + mixed.Frames.Count * 1024 / 48_000d);
        var planned = new PresentationInterval(mixed.ExpectedStartTicks!.Value / (double)Second,
            mixed.ExpectedEndTicks!.Value / (double)Second);
        new Mp4Recording(new(0, duration), 128, true, [actual], false).Require(duration, 1, 128, [planned]);
        Assert.All(mixed.Frames.Take(100), frame => Assert.Equal(1, frame[0]));
        Assert.All(mixed.Frames.Skip(100), frame => Assert.Equal(enableMic ? 2 : 1, frame[0]));
        Assert.All(clip[AudioTrackKind.Game]!.Frames, frame => Assert.Equal(1, frame[0]));
    }

    [Fact]
    public void Returning_to_a_previous_mix_keeps_the_game_only_section_without_writing_voice_to_game()
    {
        var buffer = Make(30, true, false);
        Segment(0, mic: false, mixed: true);
        Segment(1, mic: true, mixed: true);
        Segment(2, mic: false, mixed: false);
        Segment(3, mic: false, mixed: true);
        Segment(4, mic: true, mixed: true, game: false);
        buffer.SuspendSources(500 * Frame);
        buffer.Resize(30, true, false);
        buffer.NoteSourceChange(500 * Frame);
        buffer.Add(AudioTrackKind.Game, [1], 500 * Frame);
        var audio = buffer.SnapshotForClip(0, 501 * Frame, null, [AudioTrackKind.Mixed, AudioTrackKind.Game]);
        var mixed = audio[AudioTrackKind.Mixed]!;
        Assert.Equal(500, mixed.Frames.Count);
        Assert.Equal(0, mixed.ExpectedStartTicks);
        Assert.Equal(500 * Frame, mixed.ExpectedEndTicks);
        for (int i = 0; i < 500; ++i)
            Assert.Equal((i / 100) switch { 1 => 2, 4 => 3, _ => 1 }, mixed.Frames[i][0]);
        var game = audio[AudioTrackKind.Game]!;
        Assert.Equal(1, game.Frames[^1][0]);
        Assert.DoesNotContain(game.Frames, frame => frame[0] is 2 or 3);

        void Segment(int n, bool mic, bool mixed, bool game = true)
        {
            if (n != 0) buffer.SuspendSources(n * 100 * Frame);
            buffer.Resize(30, game, mic, stableMix: mixed);
            buffer.NoteSourceChange(n * 100 * Frame);
            for (int i = n * 100; i < (n + 1) * 100; ++i)
            {
                if (game) buffer.Add(AudioTrackKind.Game, [1], i * Frame);
                if (mic) buffer.Add(AudioTrackKind.Mic, [3], i * Frame);
                if (mixed) buffer.Add(AudioTrackKind.Mixed, [(byte)(!game ? 3 : mic ? 2 : 1)], i * Frame);
            }
        }
    }

    [Fact]
    public void Restarting_both_sources_does_not_replace_missing_mixed_packets_with_game_audio()
    {
        var buffer = Make(30, true, true);
        buffer.NoteSourceChange(0);
        for (int i = 0; i < 100; i++)
        {
            buffer.Add(AudioTrackKind.Game, [1], i * Frame);
            if (i < 90) buffer.Add(AudioTrackKind.Mixed, [2], i * Frame);
        }
        buffer.SuspendSources(100 * Frame);
        buffer.Resize(30, true, true, stableMix: true);
        Assert.False(buffer.ExpectedIn(AudioTrackKind.Mixed, 90 * Frame, 100 * Frame));
        var mixed = buffer.SnapshotForClip(0, 100 * Frame, null, [AudioTrackKind.Mixed])[AudioTrackKind.Mixed]!;
        Assert.Equal(90, mixed.Frames.Count);
        Assert.All(mixed.Frames, frame => Assert.Equal(2, frame[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Expired_voice_history_releases_the_extra_stereo_ring_on_add_or_resize(bool resize)
    {
        int seconds = resize ? 120 : 10;
        var buffer = Make(seconds);
        buffer.NoteSourceChange(0);
        buffer.Add(AudioTrackKind.Game, [1], 0);
        buffer.Add(AudioTrackKind.Mic, [3], 0);
        buffer.Add(AudioTrackKind.Mixed, [2], 0);
        buffer.SuspendSources(Frame);
        buffer.Resize(seconds, true, false, stableMix: true);
        buffer.NoteSourceChange(Frame);
        buffer.Add(AudioTrackKind.Game, [1], Frame);
        buffer.Add(AudioTrackKind.Mixed, [1], Frame);
        Assert.Equal(2, buffer.Snapshot(0, Frame)[AudioTrackKind.Mixed]!.Frames[0][0]);

        for (int i = 2; i < 1500; ++i)
        {
            buffer.Add(AudioTrackKind.Game, [1], i * Frame);
            buffer.Add(AudioTrackKind.Mixed, [1], i * Frame);
        }
        if (resize) buffer.ResizeWindow(10);
        Assert.Equal(Make(10, true, false).CapacityBytes, buffer.CapacityBytes);
        var latest = buffer.SnapshotForClip(1400 * Frame, 1500 * Frame, null, [AudioTrackKind.Mixed, AudioTrackKind.Game]);
        Assert.Equal(100, latest[AudioTrackKind.Mixed]!.Frames.Count);
        Assert.Equal(100, latest[AudioTrackKind.Game]!.Frames.Count);
        Assert.All(latest[AudioTrackKind.Mixed]!.Frames, frame => Assert.Equal(1, frame[0]));
    }

    [Fact]
    public void Mic_only_mix_splits_off_the_game_ring_before_the_first_voice_packet()
    {
        var buffer = new ReplayAudioBuffer();
        buffer.Allocate(10, true, false, stableMix: true);
        buffer.NoteSourceChange(0);
        buffer.Add(AudioTrackKind.Game, [1], 0);
        buffer.SuspendSources(Frame);
        buffer.Resize(10, false, true, stableMix: true);
        buffer.NoteSourceChange(Frame);
        buffer.Add(AudioTrackKind.Mic, [3], Frame);
        buffer.Add(AudioTrackKind.Mixed, [2], Frame);
        buffer.SuspendSources(2 * Frame);
        buffer.Resize(10, true, false, stableMix: true);
        buffer.NoteSourceChange(2 * Frame);
        buffer.Add(AudioTrackKind.Game, [1], 2 * Frame);
        buffer.Add(AudioTrackKind.Mixed, [1], 2 * Frame);

        var snapshot = buffer.SnapshotForClip(0, 3 * Frame, null, [AudioTrackKind.Game, AudioTrackKind.Mixed]);
        var game = snapshot[AudioTrackKind.Game]!;
        Assert.Equal(3, game.Frames.Count);
        Assert.Equal(ReplayAudioBuffer.SilentAccessUnit(AudioTrackKind.Game), game.Frames[1]);
        Assert.Equal(new byte[] { 1, 2, 1 }, snapshot[AudioTrackKind.Mixed]!.Frames.Select(frame => frame[0]));
    }

    private const long Frame = ReplayAudioBuffer.FrameTicks;
    private const long Second = 10_000_000;

    private static byte[] Payload(byte seed, int length = 400)
    {
        var data = new byte[length];
        Array.Fill(data, seed);
        return data;
    }

    private static ReplayAudioBuffer Make(int seconds, bool game = true, bool mic = true)
    {
        var buffer = new ReplayAudioBuffer { MaxDurationTicks = seconds * Second };
        buffer.Allocate(seconds, game, mic);
        return buffer;
    }

    private static void Feed(ReplayAudioBuffer buffer, int frames, long start = 0)
    {
        for (int i = 0; i < frames; i++)
        {
            long pts = start + i * Frame;
            buffer.Add(AudioTrackKind.Game, Payload((byte)i), pts);
            buffer.Add(AudioTrackKind.Mic, Payload((byte)(i + 1), 200), pts);
            buffer.Add(AudioTrackKind.Mixed, Payload((byte)(i + 2)), pts);
        }
    }

    [Fact]
    public void ЗвукХранитсяДольшеЗаказанного_ЧтобыКлипНеНачиналсяСТишины()
    {
        var buffer = Make(seconds: 5);
        Feed(buffer, frames: 30 * 47); // 30 секунд

        // Снимок видео может начаться на 15 секунд раньше заказанной границы
        long newest = 30 * 47 * Frame;
        var snapshot = buffer.Snapshot(newest - 18 * Second, newest);
        var game = snapshot[AudioTrackKind.Game]!;
        Assert.True(game.Frames.Count * Frame >= 17 * Second,
            $"в кольце {game.Frames.Count * Frame / (double)Second:F1} с вместо ~18");
    }

    [Theory]
    [InlineData(AudioTrackMode.Mixed, true, true)]
    [InlineData(AudioTrackMode.Separate, true, true)]
    [InlineData(AudioTrackMode.MicOnly, true, true)]
    [InlineData(AudioTrackMode.GameOnly, true, true)]
    [InlineData(AudioTrackMode.Mixed, false, true)]
    [InlineData(AudioTrackMode.Separate, true, false)]
    [InlineData(AudioTrackMode.MicOnly, true, false)]
    public void Selected_snapshot_only_copies_exported_tracks_and_preserves_gaps_and_timing(
        AudioTrackMode mode, bool game, bool mic)
    {
        var buffer = Make(10);
        Feed(buffer, 50);
        Feed(buffer, 50, 55 * Frame);
        var selected = ReplaySaver.TracksFor(mode, game, mic);
        byte[] silence = [0x10, 0x20];
        var all = buffer.Snapshot(Frame / 3, 106 * Frame, _ => silence);
        var copied = new List<AudioTrackKind>();
        var subset = buffer.SnapshotForClip(Frame / 3, 106 * Frame, kind =>
        {
            copied.Add(kind);
            return silence;
        }, selected);
        Assert.Equal(selected, copied);
        foreach (var kind in Enum.GetValues<AudioTrackKind>())
        {
            if (!selected.Contains(kind)) { Assert.Null(subset[kind]); continue; }
            Assert.Equal(all[kind]!.FirstPtsTicks, subset[kind]!.FirstPtsTicks);
            Assert.Equal(all[kind]!.Frames, subset[kind]!.Frames);
        }
        Assert.Equal(selected.Sum(kind => all[kind]!.Frames.Sum(f => (long)f.Length)), subset.PayloadBytes);
    }

    [Theory]
    [InlineData(0L)]      // Пакет уже за границей, первый после нажатия.
    [InlineData(-1000L)]  // PTS чуть раньше, но непрерывная шкала MP4 уже пересекла границу.
    [InlineData(1000L)]
    public void Deferred_save_does_not_add_a_second_aac_packet_after_the_video_end(long jitter)
    {
        var buffer = Make(20);
        buffer.NoteSourceChange(0);
        const long end = 10 * Second;
        for (int i = 0; i < 469; i++)
            buffer.Add(AudioTrackKind.Game, [1], (long)i * 1024 * Second / 48000);
        buffer.Add(AudioTrackKind.Game, [2], end + jitter);
        var track = buffer.SnapshotForClip(0, end, null, [AudioTrackKind.Game])[AudioTrackKind.Game]!;
        Assert.Equal(469, track.Frames.Count);
        Assert.Equal(1, track.Frames[^1][0]);
        Assert.Equal(end, track.ExpectedEndTicks);
    }

    [Fact]
    public void Clip_end_is_exclusive_even_on_a_sample_aligned_boundary()
    {
        var buffer = Make(10);
        Feed(buffer, 51);
        var track = buffer.SnapshotForClip(0, 50 * Frame, null, [AudioTrackKind.Game])[AudioTrackKind.Game]!;
        Assert.Equal(50, track.Frames.Count);
        Assert.Equal(49, track.Frames[^1][0]);
        Assert.Equal(51, buffer.Snapshot(0, 50 * Frame)[AudioTrackKind.Game]!.Frames.Count);
    }

    [Fact]
    public void Independent_snapshots_keep_their_own_track_selection_after_mode_change()
    {
        var buffer = Make(10);
        Feed(buffer, 100);
        var earlier = buffer.SnapshotForClip(0, 50 * Frame, null, [AudioTrackKind.Game, AudioTrackKind.Mic]);
        var later = buffer.SnapshotForClip(50 * Frame, 100 * Frame, null, [AudioTrackKind.Mixed]);
        buffer.Release();
        Assert.Null(earlier[AudioTrackKind.Mixed]);
        Assert.Equal(0, earlier[AudioTrackKind.Game]!.Frames[0][0]);
        Assert.Equal(1, earlier[AudioTrackKind.Mic]!.Frames[0][0]);
        Assert.Equal(52, later[AudioTrackKind.Mixed]!.Frames[0][0]);
        Assert.Null(later[AudioTrackKind.Game]);
        Assert.Null(later[AudioTrackKind.Mic]);
    }

    [Fact]
    public void СнимокКопируетДанные()
    {
        var buffer = Make(seconds: 5);
        Feed(buffer, frames: 100);
        var snapshot = buffer.Snapshot(0, 100 * Frame);
        byte first = snapshot[AudioTrackKind.Game]!.Frames[0][0];

        // Кольцо продолжает писаться поверх — снимок не меняется
        Feed(buffer, frames: 5000, start: 100 * Frame);
        Assert.Equal(first, snapshot[AudioTrackKind.Game]!.Frames[0][0]);
    }

    [Fact]
    public void СтароеВытесняетсяПоВремени()
    {
        var buffer = Make(seconds: 2);
        Feed(buffer, frames: 47 * 60); // минута

        long newest = (47 * 60 - 1) * Frame;
        var snapshot = buffer.Snapshot(0, newest);
        long covered = snapshot[AudioTrackKind.Game]!.Frames.Count * Frame;
        Assert.InRange(covered, 2 * Second, (2 + 15 + 1) * Second);
    }

    [Fact]
    public void СнимокБерётБлижайшийКНачалуКадр()
    {
        var buffer = Make(seconds: 5);
        Feed(buffer, frames: 200);

        long from = 50 * Frame + Frame / 3;   // ближе к 50-му, чем к 51-му
        var track = buffer.Snapshot(from, 150 * Frame)[AudioTrackKind.Game]!;
        Assert.Equal(50 * Frame, track.FirstPtsTicks);
        Assert.Equal(101, track.Frames.Count);
    }

    [Fact]
    public void ВыключеннаяДорожкаНеЗаводится()
    {
        var buffer = Make(seconds: 5, game: true, mic: false);
        Feed(buffer, frames: 10);
        var snapshot = buffer.Snapshot(0, 10 * Frame);
        Assert.NotNull(snapshot[AudioTrackKind.Game]);
        Assert.Null(snapshot[AudioTrackKind.Mic]);
        Assert.Null(snapshot[AudioTrackKind.Mixed]);   // смесь только при обоих источниках
    }

    [Fact]
    public void ПриНедоступномШаблонеСохраняютсяОбаОтрезка()
    {
        var buffer = Make(seconds: 10);
        Feed(buffer, frames: 100);
        Feed(buffer, frames: 100, start: 100 * Frame + 3 * Second); // разрыв в 3 секунды

        var track = buffer.Snapshot(0, 300 * Frame + 3 * Second)[AudioTrackKind.Game]!;
        Assert.Equal(341, track.Frames.Count);
        Assert.Equal(0, track.FirstPtsTicks);
        Assert.Equal(Payload(99), track.Frames[99]);
        Assert.Equal(Payload(0), track.Frames[241]);
    }

    [Theory]
    [InlineData(59.9, false)]
    [InlineData(60.1, false)]
    [InlineData(62, true)]
    [InlineData(62, false)]
    public void Long_AAC_gaps_keep_both_sides_and_reuse_one_silence_packet(double seconds, bool hasTemplate)
    {
        var buffer = Make(180);
        long pts = (long)(seconds * Second);
        buffer.Add(AudioTrackKind.Game, [1], 0);
        buffer.Add(AudioTrackKind.Game, [2], pts);
        byte[]? template = hasTemplate ? [11, 12] : null;
        var audio = buffer.Snapshot(0, pts + Frame, _ => template)[AudioTrackKind.Game]!;
        Assert.Equal(0, audio.FirstPtsTicks);
        Assert.Equal(1, audio.Frames[0][0]);
        Assert.Equal(2, audio.Frames[^1][0]);
        Assert.Equal(1 + (int)Math.Round(seconds * 48000 / 1024), audio.Frames.Count);
        Assert.Same(template ?? audio.Frames[1], audio.Frames[^2]);
    }

    [Fact]
    public void ПустойБуферОтдаётПустойСнимок()
    {
        var buffer = Make(seconds: 5);
        Assert.True(buffer.Snapshot(0, Second).IsEmpty);
    }

    [Fact]
    public void ПамятьНеРастётСверхЁмкости()
    {
        var buffer = Make(seconds: 3);
        Feed(buffer, frames: 47 * 600);
        long before = buffer.TotalBytes;
        Feed(buffer, frames: 47 * 600, start: 47 * 600 * Frame);
        Assert.InRange(buffer.TotalBytes, before * 9 / 10, before * 11 / 10);
    }

    [Fact]
    public void СменаДлиныСохраняетКадры()
    {
        var buffer = Make(seconds: 5);
        Feed(buffer, frames: 200);
        buffer.MaxDurationTicks = 20 * Second;
        buffer.Resize(20, game: true, mic: true);

        var track = buffer.Snapshot(0, 200 * Frame)[AudioTrackKind.Game]!;
        Assert.Equal(200, track.Frames.Count);
        Assert.Equal(0, track.FirstPtsTicks);
    }

    [Fact]
    public void ReleaseОтпускаетКольца()
    {
        var buffer = Make(seconds: 5);
        Feed(buffer, frames: 100);
        buffer.Release();
        Assert.Equal(0, buffer.TotalBytes);
        buffer.Add(AudioTrackKind.Game, Payload(1), 0);   // после Release просто игнорируется
        Assert.Equal(0, buffer.TotalBytes);
    }
    [Fact]
    public void РазрывЗаполняетсяТишиной()
    {
        var buffer = Make(seconds: 20);
        Feed(buffer, frames: 100);
        Feed(buffer, frames: 100, start: 100 * Frame + 2 * Second); // разрыв в 2 секунды
        var silence = new byte[] { 0x21, 0x10 };

        var track = buffer.Snapshot(0, 300 * Frame, _ => silence)[AudioTrackKind.Game]!;

        long missing = (long)Math.Round(2.0 * Second / Frame);
        Assert.Equal(0, track.FirstPtsTicks);
        Assert.Equal(200 + missing, track.Frames.Count);
        Assert.Same(silence, track.Frames[100]);
        Assert.Same(silence, track.Frames[(int)(100 + missing - 1)]);
        Assert.Equal(Payload(0), track.Frames[(int)(100 + missing)]);
    }

    [Fact]
    public void НалезающиеКадрыПропускаются()
    {
        var buffer = Make(seconds: 20);
        Feed(buffer, frames: 100);
        Feed(buffer, frames: 50, start: 95 * Frame);  // новый отсчёт кодера налез на 5 кадров

        var track = buffer.Snapshot(0, 300 * Frame, _ => new byte[2])[AudioTrackKind.Game]!;

        Assert.Equal(145, track.Frames.Count);
        Assert.Equal(Payload(99), track.Frames[99]);
        Assert.Equal(Payload(5), track.Frames[100]);
    }
}
