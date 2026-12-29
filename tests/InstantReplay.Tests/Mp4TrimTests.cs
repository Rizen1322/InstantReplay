using System.Buffers.Binary;
using Aura.Core.Saving.Mp4;
using Xunit;

namespace InstantReplay.Tests;

/// <summary>
/// Своя вырезка фрагмента: кадры копируются байт в байт с ключевого кадра,
/// точное начало и конец задаёт список правок. Источник — файл нашего же
/// мультиплексора: 4 с видео 60 fps с ключевым кадром каждую секунду, звук игры
/// с нуля и микрофон, поднявшийся на 0.5 с позже.
/// </summary>
public class Mp4TrimTests : IDisposable
{
    private static readonly byte[] Sps = Convert.FromHexString("6764001facb201405ff2e022000003000200000300f01e306490");
    private static readonly byte[] Pps = Convert.FromHexString("68ebc3cb22c0");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aura-trim-" + Guid.NewGuid().ToString("N"));

    public Mp4TrimTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Frames(List<(byte[] Data, bool Key)> frames) : IMp4VideoSource
    {
        public int Count => frames.Count;
        public ReadOnlySpan<byte> Data(int i) => frames[i].Data;
        public long Pts(int i) => i * 166_666L;
        public long Dts(int i) => i * 166_666L;
        public bool IsKeyframe(int i) => frames[i].Key;
        public long LastDuration => 166_666;
    }

    private static byte[] Nal(byte header, int length, byte fill)
    {
        var nal = new byte[length];
        Array.Fill(nal, fill);
        nal[0] = header;
        nal[^1] = 0x80;
        return nal;
    }

    private static byte[] AnnexB(params byte[][] nals) =>
        nals.SelectMany(n => new byte[] { 0, 0, 0, 1 }.Concat(n)).ToArray();

    private string Source(bool delayedFirst = false)
    {
        var frames = Enumerable.Range(0, 240).Select(i => i % 60 == 0
            ? (AnnexB(Sps, Pps, Nal(0x65, 900, (byte)i)), true)
            : (AnnexB(Nal(0x41, 300 + i, (byte)i)), false)).ToList();
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Item1) with { FrameRate = 60 };
        var game = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game audio");
        var mic = new Mp4AudioFormat(48000, 1, Mp4AudioFormat.AacLcConfig(48000, 1), 128000, "Microphone");
        var gameFrames = Enumerable.Range(0, 188).Select(i => new byte[] { 0x21, (byte)i, 0x10, 1 }).ToList();
        var micFrames = Enumerable.Range(0, 164).Select(i => new byte[] { 0x21, (byte)i, 0x20 }).ToList();

        string path = Path.Combine(_dir, "source.mp4");
        using var file = File.Create(path);
        Mp4AudioInput[] audio = [new(game, gameFrames, 0), new(mic, micFrames, 5_000_000)];
        if (delayedFirst) Array.Reverse(audio);
        Mp4ProgressiveWriter.Write(file, format, new Frames(frames), audio);
        return path;
    }

    private static (byte[] File, byte[] Moov, List<Mp4Trim.SourceTrack> Tracks) Open(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        using var stream = new MemoryStream(file);
        byte[] moov = Mp4Keyframes.ReadTopLevel(stream, "moov")!;
        return (file, moov, Mp4Trim.ReadTracks(moov));
    }

    private static byte[] Sample(byte[] file, Mp4Trim.SourceTrack t, int i) => file.AsSpan((int)t.Offsets[i], t.Sizes[i]).ToArray();

    [Fact]
    public void Video_starts_at_previous_keyframe_and_edit_list_hides_the_lead_in()
    {
        string source = Source();
        string output = Path.Combine(_dir, "cut.mp4");
        Mp4Trim.Cut(source, output, 1.5, 2.5, audioTrack: -1);

        var (src, _, srcTracks) = Open(source);
        var (dst, moov, tracks) = Open(output);
        var video = tracks.Single(t => !t.Audio);

        // Первый кадр — ключевой на 1.0 с, байт в байт; дальше всё до 2.5 с
        Assert.True(video.Key[0]);
        Assert.Equal(Sample(src, srcTracks[0], 60), Sample(dst, video, 0));
        Assert.Equal(90, video.Sizes.Length);
        Assert.Equal(Sample(src, srcTracks[0], 149), Sample(dst, video, 89));

        // Показ начинается через полсекунды медиа: ровно с 1.5 с исходника
        Assert.Equal(0, video.EmptySeconds);
        Assert.Equal(0.5, (double)video.MediaStart / video.Timescale, 3);

        // Обе звуковые дорожки на месте и показ стартует с того же момента исходника
        var audio = tracks.Where(t => t.Audio).ToList();
        Assert.Equal(2, audio.Count);
        var game = audio[0];
        Assert.True(game.Sizes.Length > 40);
        Assert.Equal(1.5, SourceTime(srcTracks[1], Sample(dst, game, 0), src) + (double)game.MediaStart / game.Timescale, 2);

        // Фильм длится ровно фрагмент; оглавление до данных, как у +faststart
        var mvhd = Mp4Keyframes.Find(moov, 8, moov.Length, "mvhd")!.Value;
        Assert.Equal(1000ul, BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(mvhd.Body + 4 + 20)));
        Assert.True(IndexOf(dst, "moov") < IndexOf(dst, "mdat"));
    }

    [Fact]
    public void Track_that_starts_after_the_cut_gets_an_empty_edit()
    {
        string source = Source();
        string output = Path.Combine(_dir, "mic.mp4");
        Mp4Trim.Cut(source, output, 0.2, 1.2, audioTrack: 1);

        var (_, _, tracks) = Open(output);
        var mic = tracks.Single(t => t.Audio);
        Assert.Equal(1, mic.Stsd.AsSpan().IndexOf("mp4a"u8) > 0 ? 1 : 0);
        Assert.Equal(0x20, Open(output).File[(int)mic.Offsets[0] + 2]);   // это именно микрофон
        // Микрофон поднялся на 0.5 с, фрагмент с 0.2 с: 0.3 с тишины в начале
        Assert.Equal(0.3, mic.EmptySeconds, 2);
        Assert.Equal(0, mic.MediaStart);
        Assert.Equal(2, tracks.Count);
    }

    [Fact]
    public void Cut_past_the_end_takes_everything_to_the_last_frame()
    {
        string source = Source();
        string output = Path.Combine(_dir, "end.mp4");
        // Конец за пределами файла — берём до конца
        Mp4Trim.Cut(source, output, 3.2, 10, audioTrack: 0);
        var (_, _, tracks) = Open(output);
        var video = tracks.Single(t => !t.Audio);
        Assert.Equal(60, video.Sizes.Length);  // с ключевого на 3.0 с до последнего кадра
        Assert.Single(tracks, t => t.Audio);
    }

    [Fact]
    public void Cut_without_audio_leaves_only_the_video_track()
    {
        string source = Source();
        string output = Path.Combine(_dir, "silent-cut.mp4");
        Mp4Trim.Cut(source, output, 1.5, 2.5, audioTrack: -2);
        var (_, _, tracks) = Open(output);
        Assert.Single(tracks);
        Assert.False(tracks[0].Audio);
        Assert.Equal(90, tracks[0].Sizes.Length);
    }

    [Fact]
    public void Missing_requested_track_never_becomes_another_track_or_a_silent_clip()
    {
        string source = Source();
        string single = Path.Combine(_dir, "single.mp4");
        string silent = Path.Combine(_dir, "mute.mp4");
        string output = Path.Combine(_dir, "missing.mp4");
        Mp4Trim.Cut(source, single, 0, 3, 0);
        Mp4Trim.Cut(source, silent, 0, 3, -2);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Cut(single, output, 0, 1, 1));
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Cut(silent, output, 0, 1, 0));
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Cut(source, output, 0, 1, 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => Mp4Trim.Cut(source, output, 0, 1, -3));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Mixer_uses_original_track_numbers_when_the_first_track_starts_after_the_cut()
    {
        string source = Source(delayedFirst: true);
        string output = Path.Combine(_dir, "mix.mp4");
        int ordinal = -1;
        Mp4Trim.Cut(source, output, 0, .25, audioTrack: -1, mix: clips =>
        {
            var earlyTrack = Assert.Single(clips);
            ordinal = earlyTrack.SourceTrackIndex;
            return earlyTrack;
        });
        Assert.Equal(1, ordinal);
        Assert.Single(Open(output).Tracks, t => t.Audio);
    }

    [Fact]
    public void Concat_releases_malformed_and_earlier_parts_immediately_on_open_failure()
    {
        string valid = Source();
        string missingMoov = Path.Combine(_dir, "missing-moov.mp4");
        string output = Path.Combine(_dir, "not-created.mp4");
        File.WriteAllBytes(missingMoov, [0, 0, 0, 8, 0x66, 0x72, 0x65, 0x65]);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            string[] parts = attempt % 2 == 0 ? [missingMoov, valid] : [valid, missingMoov];
            Assert.Throws<NotSupportedException>(() => Mp4Trim.Concat(parts, [1, 1], output));
            Assert.False(File.Exists(output));
            // Первое же эксклюзивное открытие должно пройти без GC и ожидания финализаторов.
            using var broken = File.Open(missingMoov, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var previous = File.Open(valid, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    [Fact]
    public void Concat_keeps_every_cut_and_uses_multiple_edits()
    {
        string source = Source();
        string first = Path.Combine(_dir, "first.mp4"), second = Path.Combine(_dir, "second.mp4");
        Mp4Trim.Cut(source, first, 0.5, 1.5, 0);
        Mp4Trim.Cut(source, second, 2.5, 3.5, 0);
        string output = Path.Combine(_dir, "joined.mp4");
        // Эта синтетика не содержит декодируемого звука. Подставляем результат
        // кодера на 2 секунды, проверяя переданные ему границы и запись индекса.
        Assert.Throws<NotSupportedException>(() => Mp4Trim.Concat([first, second], [1.0, 1.0], output));
        Assert.False(File.Exists(output));
        Mp4Trim.Concat([first, second], [1.0, 1.0], output, joinAudio: parts =>
        {
            var clips = parts.ToArray();
            Assert.Equal(new double[] { 1, 2 }, clips.Select(c => c.EndSeconds));
            Assert.All(clips, c => Assert.InRange(c.Clip!.StartSeconds, -0.53, -0.49));
            return clips[0].Clip! with { StartSeconds = 0, Frames = Enumerable.Repeat<byte[]>([1, 2], 94).ToArray() };
        });

        var (_, moov, tracks) = Open(output);
        var video = tracks.Single(t => !t.Audio);
        Assert.Equal(180, video.Sizes.Length);
        Assert.Single(tracks, t => t.Audio);
        var audio = tracks.Single(t => t.Audio);
        Assert.Equal(96_000, audio.Dts[^1] + audio.LastDuration);
        Assert.Equal(94, audio.Sizes.Length);
        Assert.True(video.Sizes.Length > 0);
        Assert.Contains("elst", System.Text.Encoding.ASCII.GetString(moov));

        string recut = Path.Combine(_dir, "recut.mp4");
        Assert.Throws<NotSupportedException>(() => Mp4Trim.Cut(output, recut, 0.75, 1.25, 0));
        Assert.Throws<NotSupportedException>(() => Mp4Trim.ReadAudio(output));
        Assert.Throws<NotSupportedException>(() => Mp4Trim.MixAudio(output, recut, a => a[0]));
        Assert.Throws<NotSupportedException>(() => Mp4Trim.Remux(output, recut, [0], a => a[0], null, default));
        Assert.Empty(Mp4Trim.ReadTrackTimings(output));
        Assert.False(File.Exists(recut));
    }

    [Fact]
    public void Auto_export_does_not_copy_a_hidden_GOP_from_a_previous_edit()
    {
        string source = Source(), cut = Path.Combine(_dir, "hidden.mp4");
        Mp4Trim.Cut(source, cut, 0.5, 1.5, 0);
        string output = Path.Combine(_dir, "published.mp4");
        Assert.Throws<NotSupportedException>(() =>
            Mp4Trim.CutForExport(cut, output, 0, 1, 0, null, default, null, allowHidden: false));
        Assert.False(File.Exists(output));
        Mp4Trim.CutForExport(cut, output, 0, 1, 0, null, default, null, allowHidden: true);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void Packet_aligned_audio_is_copied_without_an_encoder()
    {
        string source = Source(), cut = Path.Combine(_dir, "aligned.mp4");
        Mp4Trim.Cut(source, cut, 0, 1.024, 0);
        string output = Path.Combine(_dir, "joined.mp4");
        Mp4Trim.Concat([cut, cut], [1.024, 1.024], output);
        var (file, _, tracks) = Open(output);
        var audio = tracks.Single(t => t.Audio);
        Assert.Equal(96, audio.Sizes.Length);
        Assert.Equal(98_304, audio.Dts[^1] + audio.LastDuration);
        for (int i = 0; i < 48; i++) Assert.Equal(Sample(file, audio, i), Sample(file, audio, i + 48));
    }

    [Fact]
    public void Short_audio_from_joiner_is_rejected_before_publication()
    {
        string source = Source(), cut = Path.Combine(_dir, "cut.mp4");
        Mp4Trim.Cut(source, cut, 0, 1, 0);
        string output = Path.Combine(_dir, "joined.mp4");
        Assert.Throws<InvalidDataException>(() =>
            Mp4Trim.Concat([cut, cut], [1, 1], output, joinAudio: parts => parts.First().Clip!));
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(8)]     // обычный mdat
    [InlineData(16)]    // mdat с 64-битным размером
    public void Co64_starts_exactly_above_four_gigabytes(int mdatHeader)
    {
        // Граница — суммарный размер файла: ftyp 32 байта, moov 4 КБ, данные —
        // остальное. Ровно uint.MaxValue ещё влезает в 32-битный stco, на байт
        // больше — уже co64.
        const long ftyp = 32, moov = 4096;
        long data = uint.MaxValue - ftyp - moov - mdatHeader;
        Assert.False(Mp4Trim.NeedsCo64(ftyp, data, mdatHeader, (int)moov));
        Assert.True(Mp4Trim.NeedsCo64(ftyp, data + 1, mdatHeader, (int)moov));

        // moov — полноправное слагаемое: если под него не оставить места,
        // те же данные в 32 бита уже не влезают
        Assert.True(Mp4Trim.NeedsCo64(ftyp, uint.MaxValue - ftyp - mdatHeader, mdatHeader, (int)moov));
    }

    [Fact]
    public void Old_fragmented_recording_cuts_the_same_as_its_converted_copy()
    {
        var frames = Enumerable.Range(0, 240).Select(i => i % 60 == 0
            ? (AnnexB(Sps, Pps, Nal(0x65, 900, (byte)i)), true)
            : (AnnexB(Nal(0x41, 300 + i, (byte)i)), false)).ToList();
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], frames[0].Item1) with { FrameRate = 60 };
        var game = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game audio");
        var ms = new MemoryStream();
        byte[] fragmented;
        using (var writer = new FragmentedMp4Writer(ms, format, [game]))
        {
            for (int i = 0; i < frames.Count; i++)
            {
                writer.WriteVideo(frames[i].Item1, i * 166_666, i * 166_666, frames[i].Item2);
                // Звук поднялся на 0.4 с позже видео
                if (i >= 24) writer.WriteAudio(0, [0x21, (byte)i, 0x10], i * 166_666L);
            }
            fragmented = ms.ToArray();   // как запись до 2.0.7: без обычного оглавления
            writer.Finish(166_666);
        }
        string fragPath = Path.Combine(_dir, "frag.mp4"), plainPath = Path.Combine(_dir, "plain.mp4");
        File.WriteAllBytes(fragPath, fragmented);
        File.WriteAllBytes(plainPath, fragmented);
        Assert.True(Mp4Defragment.ConvertFile(plainPath));

        string a = Path.Combine(_dir, "a.mp4"), b = Path.Combine(_dir, "b.mp4");
        Mp4Trim.Cut(fragPath, a, 1.2, 2.7, -1);
        Mp4Trim.Cut(plainPath, b, 1.2, 2.7, -1);

        var (fa, _, ta) = Open(a);
        var (fb, _, tb) = Open(b);
        Assert.Equal(tb.Count, ta.Count);
        Assert.Equal(2, ta.Count);
        for (int n = 0; n < ta.Count; n++)
        {
            Assert.Equal(tb[n].Sizes, ta[n].Sizes);
            Assert.Equal(tb[n].Dts, ta[n].Dts);
            Assert.Equal(tb[n].Key, ta[n].Key);
            // Обычная копия хранит задержку звука в мс шкалы фильма, фрагменты — точный DTS
            Assert.InRange(Math.Abs(tb[n].MediaStart - ta[n].MediaStart), 0, tb[n].Timescale / 1000 + 1);
            Assert.Equal(tb[n].EmptySeconds, ta[n].EmptySeconds, 3);
            for (int i = 0; i < ta[n].Sizes.Length; i++) Assert.Equal(Sample(fb, tb[n], i), Sample(fa, ta[n], i));
        }
        Assert.DoesNotContain("iso5", System.Text.Encoding.ASCII.GetString(fa, 0, 32));
    }

    [Fact]
    public void Mixed_preview_contains_only_audio_and_preserves_start_delays()
    {
        string source = Source();
        string output = Path.Combine(_dir, "preview.m4a");
        IReadOnlyList<Mp4Trim.AacClip>? given = null;
        byte[] config = Mp4AudioFormat.AacLcConfig(48000, 2);
        Mp4Trim.MixAudio(source, output, tracks =>
        {
            given = tracks;
            return new Mp4Trim.AacClip(48000, 2, config, 192000, tracks[0].Frames, 0);
        });
        Assert.NotNull(given);
        Assert.Equal(2, given.Count);
        Assert.Equal(0, given[0].StartSeconds, 4);
        Assert.Equal(0.5, given[1].StartSeconds, 4);
        var (_, _, tracks) = Open(output);
        var audio = Assert.Single(tracks);
        Assert.True(audio.Audio);
        Assert.Equal("Mixed audio", audio.Name);
        Assert.Equal(given[0].Frames.Count, audio.Sizes.Length);
    }

    [Fact]
    public void Mixed_audio_replaces_the_separate_tracks_with_one()
    {
        string source = Source();
        string output = Path.Combine(_dir, "mixed.mp4");
        IReadOnlyList<Mp4Trim.AacClip>? given = null;
        var config = Mp4AudioFormat.AacLcConfig(48000, 2);
        // Подставной микшер: 30 кадров с номерами, начало — самое раннее из дорожек
        Mp4Trim.Cut(source, output, 1.5, 2.0, -1, mix: tracks =>
        {
            given = tracks;
            return new Mp4Trim.AacClip(48000, 2, config, 192000,
                Enumerable.Range(0, 30).Select(i => new byte[] { 0x21, (byte)i, 0x77 }).ToList(),
                tracks.Min(t => t.StartSeconds));
        });

        // Микшер получил обе дорожки, начиная с ключевого кадра видео (1.0 с) — микрофон с 0.5 с
        Assert.NotNull(given);
        Assert.Equal(2, given!.Count);
        Assert.Equal([2, 1], given.Select(t => t.Channels));
        Assert.True(given[0].StartSeconds <= 1.0 && given[0].StartSeconds > 0.97);
        Assert.Equal(Mp4AudioFormat.AacLcConfig(48000, 1), given[1].Config);
        Assert.Equal(128000, given[1].Bitrate);

        var (file, _, tracks) = Open(output);
        var audio = Assert.Single(tracks, t => t.Audio);
        Assert.Equal("Mixed audio", audio.Name);
        Assert.Equal(48000, audio.Timescale);
        Assert.Equal(config, Mp4Trim.ParseMp4a(audio.Stsd).Config);
        Assert.Equal(new byte[] { 0x21, 0, 0x77 }, Sample(file, audio, 0));
        // Ноль фрагмента — ровно 1.5 с исходника и на сведённой дорожке
        Assert.Equal(1.5, given[0].StartSeconds + (double)audio.MediaStart / audio.Timescale, 3);
    }

    /// <summary>Время сэмпла звука в исходнике по его байтам (второй байт — номер кадра AAC).</summary>
    private static double SourceTime(Mp4Trim.SourceTrack srcTrack, byte[] sample, byte[] src)
    {
        int index = sample[1];
        return srcTrack.DtsTime(index);
    }

    private static int IndexOf(byte[] file, string type)
    {
        int pos = 0;
        while (pos + 8 <= file.Length)
        {
            if (System.Text.Encoding.ASCII.GetString(file, pos + 4, 4) == type) return pos;
            pos += (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
        }
        return -1;
    }
}
