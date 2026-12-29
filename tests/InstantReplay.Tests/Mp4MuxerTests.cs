using System.Buffers.Binary;
using Aura.Core.Saving.Mp4;
using Xunit;

namespace InstantReplay.Tests;

/// <summary>
/// Свой мультиплексор MP4. Наборы параметров — настоящие (из потоков libx264,
/// libx265 и SVT-AV1), кадры — синтетические: мультиплексору важна раскладка
/// байт, а не содержимое срезов. Полная проверка декодером делалась ffmpeg и
/// Media Foundation на реальных клипах; здесь закреплена структура файла.
/// </summary>
public partial class Mp4MuxerTests
{
    private static readonly byte[] H264Sps = Convert.FromHexString("6764001facb201405ff2e022000003000200000300f01e306490");
    private static readonly byte[] H264Pps = Convert.FromHexString("68ebc3cb22c0");
    private static readonly byte[] HevcVps = Convert.FromHexString("40010c01ffff01600000030090000003000003005a928090");
    private static readonly byte[] HevcSps = Convert.FromHexString("42010101600000030090000003000003005aa0050201696592a4932bc05a020000030002000003007810");
    private static readonly byte[] HevcPps = Convert.FromHexString("4401c172b46240");
    private static readonly byte[] Av1SequenceHeader = Convert.FromHexString("0a0c020000256627fb38d5f30080");

    private static byte[] AnnexB(params byte[][] nals)
    {
        var ms = new MemoryStream();
        foreach (var nal in nals) { ms.Write([0, 0, 0, 1]); ms.Write(nal); }
        return ms.ToArray();
    }

    /// <summary>
    /// Синтетический срез. Последний байт не нулевой — как у настоящего NAL-блока
    /// (rbsp_stop_one_bit): нули в хвосте мультиплексор законно считает частью
    /// следующего стартового кода.
    /// </summary>
    private static byte[] Slice(byte header, int length, byte fill)
    {
        var nal = new byte[length];
        Array.Fill(nal, fill);
        nal[0] = header;
        nal[^1] = 0x80;
        return nal;
    }

    private sealed class Frames(List<(byte[] Data, bool Key)> frames, long frameTicks, int[]? presentationSlots = null) : IMp4VideoSource
    {
        public int Count => frames.Count;
        public ReadOnlySpan<byte> Data(int i) => frames[i].Data;
        public long Pts(int i) => (presentationSlots?[i] ?? i) * frameTicks;
        public long Dts(int i) => i * frameTicks;
        public bool IsKeyframe(int i) => frames[i].Key;
        public long LastDuration => frameTicks;
    }

    /// <summary>Найти бокс по пути вида "moov/trak/mdia/minf/stbl/stsz".</summary>
    private static (int Offset, int Size) Find(byte[] file, string path, int start = 0, int end = -1)
    {
        if (end < 0) end = file.Length;
        string[] parts = path.Split('/', 2);
        int pos = start;
        while (pos + 8 <= end)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(file, pos + 4, 4);
            if (size < 8) break;
            if (type == parts[0])
                return parts.Length == 1 ? (pos, size) : Find(file, parts[1], pos + 8, pos + size);
            pos += size;
        }
        return (-1, 0);
    }

    private static List<(byte[], bool)> H264Clip(int count)
    {
        var list = new List<(byte[], bool)>();
        for (int i = 0; i < count; i++)
        {
            bool key = i % 60 == 0;
            byte[] frame = key
                ? AnnexB(Convert.FromHexString("0910"), H264Sps, H264Pps, Slice(0x65, 900, (byte)i))
                : AnnexB(Slice(0x41, 300 + i, (byte)i));
            list.Add((frame, key));
        }
        return list;
    }

    private static uint FirstSampleSize(byte[] file, int stsz)
    {
        uint fixedSize = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsz + 12));
        return fixedSize != 0 ? fixedSize : BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsz + 20));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recording_aac_omits_video_tables_without_changing_the_final_moov(bool co64)
    {
        var full = new Mp4Defragment.TrackIndex { FirstDts = 30720 };
        var audio = new Mp4Defragment.TrackIndex(recordVideoTables: false) { FirstDts = 30720 };
        foreach (var index in new[] { full, audio })
        {
            index.Chunks.Add((2048, 4096));
            for (int i = 0; i < 4096; i++) index.Add(200 + i % 17, 1024, 0, true);
        }
        var format = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 128000, "Game");
        var stsd = new BoxWriter();
        stsd.BeginFull("stsd", 0, 0);
        stsd.U32(1);
        format.WriteSampleEntry(stsd);
        stsd.End();
        var track = new Mp4Defragment.Track(2, true, 48000, 0, 0, "Game", stsd.ToArray(), 0, full);
        Assert.Empty(audio.Cts);
        Assert.Equal(0, audio.Cts.DensePages);
        Assert.Equal(0, audio.Sync.Capacity);
        Assert.Equal(Mp4Defragment.BuildMoov([track], co64),
                     Mp4Defragment.BuildMoov([track with { Index = audio }], co64));
    }

    [Fact]
    public void Progressive_file_has_moov_before_mdat_and_consistent_tables()
    {
        var frames = H264Clip(120);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Item1)
                     with { FrameRate = 60 };
        var aac = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game audio");
        var audio = Enumerable.Range(0, 94).Select(i => new byte[] { 0x21, (byte)i, 0x10 }).ToList();

        var ms = new MemoryStream();
        long written = Mp4ProgressiveWriter.Write(ms, format, new Frames(frames, 166_666),
                                                  [new Mp4AudioInput(aac, audio, 0)]);
        byte[] file = ms.ToArray();
        Assert.Equal(file.Length, written);

        var moov = Find(file, "moov");
        var mdat = Find(file, "mdat");
        Assert.True(moov.Offset >= 0 && mdat.Offset > moov.Offset, "оглавление обязано идти до данных");

        // Размер сэмпла: SPS/PPS/AUD выброшены, у среза 4 байта длины вместо стартового кода
        var stsz = Find(file, "moov/trak/mdia/minf/stbl/stsz");
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsz.Offset + 16));
        Assert.Equal(120, count);
        int first = (int)FirstSampleSize(file, stsz.Offset);
        Assert.Equal(4 + 900, first);

        // Смещение первого куска ведёт прямо на длину первого среза
        var stco = Find(file, "moov/trak/mdia/minf/stbl/stco");
        int chunk0 = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stco.Offset + 16));
        Assert.Equal(900, (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(chunk0)));
        Assert.Equal(0x65, file[chunk0 + 4]);

        // Ключевые: 1 и 61
        var stss = Find(file, "moov/trak/mdia/minf/stbl/stss");
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stss.Offset + 12)));
        Assert.Equal(61u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stss.Offset + 20)));

        // Шкала fps×1000: каждый кадр ровно 1000 единиц — «60/1», а не 59.9999
        var stts = Find(file, "moov/trak/mdia/minf/stbl/stts");
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stts.Offset + 12)));
        Assert.Equal(1000u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stts.Offset + 20)));
    }

    private const long ReorderedFrameTicks = 400_000; // 25 fps, 40 ms per frame

    private static (Mp4VideoFormat Format, Frames Frames) ReorderedClip(int firstPresentationSlot)
    {
        var frames = H264Clip(4);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], frames[0].Item1)
            with { FrameRate = 25 };
        // Sample 2 (a reference frame) presents last, after both following B-frames.
        int[] presentationSlots = [firstPresentationSlot, 4, firstPresentationSlot + 1, firstPresentationSlot + 2];
        return (format, new Frames(frames, ReorderedFrameTicks, presentationSlots));
    }

    private static void AssertVideoEdit(byte[] file, long expectedStart, long expectedEnd, ulong expectedDuration)
    {
        var elst = Find(file, "moov/trak/edts/elst");
        var mvhd = Find(file, "moov/mvhd");
        var tkhd = Find(file, "moov/trak/tkhd");
        var mdhd = Find(file, "moov/trak/mdia/mdhd");
        Assert.True(elst.Offset >= 0, "Video edit list is missing");
        Assert.Equal(1, file[elst.Offset + 8]); // v1: 64-bit duration and media start
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(elst.Offset + 12)));
        ulong duration = BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(elst.Offset + 16));
        long start = BinaryPrimitives.ReadInt64BigEndian(file.AsSpan(elst.Offset + 24));
        uint movieScale = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(mvhd.Offset + 28));
        uint mediaScale = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(mdhd.Offset + 28));
        Assert.Equal(expectedStart, start);
        Assert.Equal(expectedEnd, start + (long)duration * mediaScale / movieScale);
        Assert.Equal(expectedDuration, duration);
        Assert.Equal(duration, BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(tkhd.Offset + 36)));
        Assert.Equal(duration, BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(mvhd.Offset + 32)));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public void Progressive_video_edit_keeps_the_last_presented_B_frame_group(bool manualRecording, int firstPresentationSlot)
    {
        var (format, frames) = ReorderedClip(firstPresentationSlot);
        using var output = new MemoryStream();
        if (manualRecording)
        {
            using var writer = new FragmentedMp4Writer(output, format, []);
            for (int i = 0; i < frames.Count; i++)
                writer.WriteVideo(frames.Data(i), frames.Pts(i), frames.Dts(i), frames.IsKeyframe(i));
            writer.Finish(frames.LastDuration);
        }
        else
        {
            Mp4ProgressiveWriter.Write(output, format, frames, []);
        }

        byte[] file = output.ToArray();
        AssertVideoEdit(file, firstPresentationSlot * 1000, 5000, (ulong)(5 - firstPresentationSlot) * 40);
        var mdhd = Find(file, "moov/trak/mdia/mdhd");
        Assert.Equal(4000uL, BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(mdhd.Offset + 32)));
    }

    [Fact]
    public void Explicit_trim_still_hides_the_B_frame_presentation_tail()
    {
        var (format, frames) = ReorderedClip(firstPresentationSlot: 1);
        string source = Path.Combine(Path.GetTempPath(), $"aura-b-frames-{Guid.NewGuid():N}.mp4");
        string output = source + ".cut.mp4";
        try
        {
            using (var file = File.Create(source)) Mp4ProgressiveWriter.Write(file, format, frames, []);
            Mp4Trim.Cut(source, output, 0.04, 0.14, audioTrack: -2);

            byte[] fileBytes = File.ReadAllBytes(output);
            var stsz = Find(fileBytes, "moov/trak/mdia/minf/stbl/stsz");
            Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(fileBytes.AsSpan(stsz.Offset + 16)));
            AssertVideoEdit(fileBytes, 2000, 4500, 100);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    [Fact]
    public void Hevc_config_carries_all_parameter_sets()
    {
        byte[] key = AnnexB(HevcVps, HevcSps, HevcPps, Slice(0x26, 500, 1));
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.Hevc, 640, 360, [], key);
        byte[] hvcC = format.DecoderConfig;
        Assert.Equal(1, hvcC[0]);
        Assert.Equal(3, hvcC[22]);                         // три массива: VPS, SPS, PPS
        Assert.Equal(0x80 | 32, hvcC[23]);
        Assert.Equal(1, hvcC[1] & 0x1F);                   // Main
        Assert.Equal(4 + 500, VideoSamples.Size(Mp4VideoCodec.Hevc, key));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(120)]
    public void Half_second_chunks_do_not_accumulate_per_frame_tick_rounding(int fps)
    {
        var frames = H264Clip(fps * 2);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Item1)
            with { FrameRate = fps };
        using var stream = new MemoryStream();
        Mp4ProgressiveWriter.Write(stream, format, new Frames(frames, 10_000_000 / fps), []);
        byte[] file = stream.ToArray();
        var stsc = Find(file, "moov/trak/mdia/minf/stbl/stsc");
        Assert.Equal((uint)(fps / 2), BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsc.Offset + 20)));
    }

    [Fact]
    public void Av1_config_is_built_from_sequence_header()
    {
        byte[] td = [0x12, 0x00];
        byte[] frame = [0x32, 0x03, 1, 2, 3];              // OBU_FRAME с полем размера
        byte[] tu = [.. td, .. Av1SequenceHeader, .. frame];

        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.Av1, 640, 360, [], tu);
        Assert.Equal(0x81, format.DecoderConfig[0]);
        Assert.Equal(Av1SequenceHeader, format.DecoderConfig[4..]);
        Assert.False(format.TenBit);
        // Разделитель временных единиц в сэмпл не попадает
        Assert.Equal(Av1SequenceHeader.Length + frame.Length, VideoSamples.Size(Mp4VideoCodec.Av1, tu));
    }

    [Fact]
    public void Fragmented_file_is_playable_prefix_and_has_random_access_table()
    {
        var frames = H264Clip(300);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], frames[0].Item1)
                     with { FrameRate = 60 };
        var ms = new MemoryStream();
        byte[] whileRecording;
        byte[] file;
        using (var writer = new FragmentedMp4Writer(ms, format, []))
        {
            for (int i = 0; i < frames.Count; i++)
                writer.WriteVideo(frames[i].Item1, i * 166_666, i * 166_666, frames[i].Item2);
            // Пока запись идёт, файл фрагментированный: переживёт падение процесса
            whileRecording = ms.ToArray();
            writer.Finish(166_666);
        }
        file = ms.ToArray();

        Assert.True(Find(whileRecording, "moov/mvex/trex").Offset > 0);
        Assert.True(CountTopLevel(whileRecording, "moof") >= 2, "фрагментов меньше двух");

        // После закрытия — обычный MP4 для Vegas: один moov с полными таблицами,
        // фрагменты и старый заголовок стали «free», данные на месте
        Assert.Equal(0, CountTopLevel(file, "moof"));
        Assert.Equal(0, CountTopLevel(file, "mfra"));
        Assert.Equal(1, CountTopLevel(file, "moov"));
        var moov = Find(file, "moov");
        Assert.Equal(-1, Find(file, "mvex", moov.Offset + 8, moov.Offset + moov.Size).Offset);
        var stsz = Find(file, "moov/trak/mdia/minf/stbl/stsz");
        Assert.Equal(300u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsz.Offset + 16)));
        Assert.Equal("mp42", System.Text.Encoding.ASCII.GetString(file, 24, 4));

        // Первый кусок оглавления указывает на первый кадр: размер из stsz совпадает
        // с длиной NAL, записанной в начале данных
        var stco = Find(file, "moov/trak/mdia/minf/stbl/stco");
        uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stco.Offset + 16));
        uint firstSize = FirstSampleSize(file, stsz.Offset);
        uint nal = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)firstChunk));
        Assert.True(nal + 4 <= firstSize, $"NAL {nal} не лезет в сэмпл {firstSize}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_IDR_preserves_the_prefix_without_forging_seek_points(bool resumeKeyframes)
    {
        const int fps = 30;
        var idr = H264Clip(1)[0].Item1;
        var delta = AnnexB(Slice(0x41, 128, 3));
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], idr) with { FrameRate = fps };
        using var output = new MemoryStream();
        using var writer = new FragmentedMp4Writer(output, format, []);
        const int count = 14 * fps;
        for (int i = 0; i < count; ++i)
        {
            bool key = i == 0 || resumeKeyframes && i == 9 * fps;
            long time = i * TimeSpan.TicksPerSecond / fps;
            writer.WriteVideo(key ? idr : delta, time, time, key);
        }

        // Имитируем обрыв до Finish. Продолжения GOP читаются только вместе с началом файла.
        using var prefix = new MemoryStream(output.ToArray());
        var track = Assert.Single(Mp4Defragment.ReadFragmented(prefix)!);
        Assert.InRange(track.Index.Sizes.Count, count - 4 * fps, count - 1);
        Assert.True(track.Index.Chunks.Count >= 3);
        Assert.Equal(resumeKeyframes ? new[] { 1, 271 } : new[] { 1 }, track.Index.Sync);

        writer.Finish(TimeSpan.TicksPerSecond / fps);
        byte[] file = output.ToArray();
        var sizes = Find(file, "moov/trak/mdia/minf/stbl/stsz");
        var keys = Find(file, "moov/trak/mdia/minf/stbl/stss");
        Assert.Equal((uint)count, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(sizes.Offset + 16)));
        Assert.Equal(resumeKeyframes ? 2u : 1u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(keys.Offset + 12)));
        if (resumeKeyframes) Assert.Equal(271u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(keys.Offset + 20)));
        // Гибридный файл сохраняет старый tfra внутри mdat. Индексировать можно только IDR.
        int tfra = file.AsSpan().IndexOf("tfra"u8);
        Assert.True(tfra > 0);
        Assert.Equal(resumeKeyframes ? 2u : 1u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(tfra + 16)));
    }

    [Fact]
    public void Old_fragmented_file_is_converted_in_place()
    {
        var frames = H264Clip(300);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], frames[0].Item1)
                     with { FrameRate = 60 };
        var ms = new MemoryStream();
        byte[] fragmented;
        using (var writer = new FragmentedMp4Writer(ms, format, []))
        {
            for (int i = 0; i < frames.Count; i++)
                writer.WriteVideo(frames[i].Item1, i * 166_666, i * 166_666, frames[i].Item2);
            // Файл, записанный до 2.0.7: фрагменты без обычного оглавления
            fragmented = ms.ToArray();
            writer.Finish(166_666);
        }

        string path = Path.Combine(Path.GetTempPath(), $"aura-defrag-{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(path, fragmented);
            Assert.True(Mp4Defragment.IsFragmented(path));
            Assert.True(Mp4Defragment.NeedsVegasFix(path));   // старый фрагментированный файл
            Assert.True(Mp4Defragment.ConvertFile(path));
            Assert.False(Mp4Defragment.IsFragmented(path));
            Assert.False(Mp4Defragment.NeedsVegasFix(path));
            Assert.False(Mp4Defragment.ConvertFile(path));   // второй раз делать нечего

            byte[] file = File.ReadAllBytes(path);
            Assert.Equal(0, CountTopLevel(file, "moof"));
            Assert.Equal(1, CountTopLevel(file, "moov"));
            var stsz = Find(file, "moov/trak/mdia/minf/stbl/stsz");
            // Во фрагментах до Finish лежат все кадры, кроме последнего незакрытого фрагмента
            uint samples = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsz.Offset + 16));
            Assert.True(samples > 0 && samples <= 300, $"сэмплов {samples}");
            var stco = Find(file, "moov/trak/mdia/minf/stbl/stco");
            uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stco.Offset + 16));
            uint firstSize = FirstSampleSize(file, stsz.Offset);
            uint nal = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)firstChunk));
            Assert.True(nal + 4 <= firstSize);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Hybrid_recording_with_two_audio_tracks_closes_as_plain_mp4()
    {
        // Раньше запись с двумя дорожками звука оставалась фрагментированной.
        // Гибридный MP4, как у OBS: снаружи только ftyp, один mdat и moov.
        var frames = H264Clip(300);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], frames[0].Item1)
                     with { FrameRate = 60 };
        var game = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game audio");
        var mic = new Mp4AudioFormat(48000, 1, Mp4AudioFormat.AacLcConfig(48000, 1), 128000, "Microphone");
        var ms = new MemoryStream();
        byte[] whileRecording;
        using (var writer = new FragmentedMp4Writer(ms, format, [game, mic]))
        {
            var aac = new byte[300];
            for (int i = 0; i < frames.Count; i++)
            {
                writer.WriteVideo(frames[i].Item1, i * 166_666, i * 166_666, frames[i].Item2);
                long audioPts = i * 166_666L;
                writer.WriteAudio(0, aac, audioPts);
                writer.WriteAudio(1, aac, audioPts);
            }
            whileRecording = ms.ToArray();
            writer.Finish(166_666);
        }
        byte[] file = ms.ToArray();

        // Пока пишется: заглушка «free» сразу за ftyp, дальше обычный фрагментированный файл
        Assert.Equal(1, CountTopLevel(whileRecording, "free"));
        Assert.True(Find(whileRecording, "moov/mvex").Offset > 0);

        var top = TopLevelTypes(file);
        Assert.Equal(["ftyp", "mdat", "moov"], top);
        var moov = Find(file, "moov");
        Assert.Equal(-1, Find(file, "mvex", moov.Offset + 8, moov.Offset + moov.Size).Offset);
        Assert.Equal(3, CountChildren(file, moov.Offset, moov.Size, "trak"));
        Assert.Equal("mp42", System.Text.Encoding.ASCII.GetString(file, 24, 4));

        // Кадры на месте: первый кусок оглавления указывает на NAL внутри mdat
        var stsz = Find(file, "moov/trak/mdia/minf/stbl/stsz");
        var stco = Find(file, "moov/trak/mdia/minf/stbl/stco");
        uint firstChunk = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stco.Offset + 16));
        uint firstSize = FirstSampleSize(file, stsz.Offset);
        uint nal = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)firstChunk));
        Assert.True(nal + 4 <= firstSize);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public void Long_audio_gap_is_filled_so_sound_stays_with_its_video(int channels, bool codecProvidedSilence)
    {
        // Разрыв звука в 90 с: раньше тишиной закрывалось только до минуты, и звук
        // после разрыва ложился вплотную к прошлому, на 90 с раньше своего видео
        var frames = H264Clip(960);                       // 96 с по 100 мс
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], frames[0].Item1)
                     with { FrameRate = 10 };
        var game = new Mp4AudioFormat(48000, channels, Mp4AudioFormat.AacLcConfig(48000, channels), 192000, "Game audio")
        { SilentFrame = codecProvidedSilence ? [0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C] : null };
        var ms = new MemoryStream();
        long frameTicks = 1024L * 10_000_000 / 48000;
        long nextAudio = 0;
        using (var writer = new FragmentedMp4Writer(ms, format, [game]))
        {
            var aac = new byte[300];
            for (int i = 0; i < frames.Count; i++)
            {
                long pts = i * 1_000_000L;
                writer.WriteVideo(frames[i].Item1, pts, pts, frames[i].Item2);
                for (; nextAudio <= pts; nextAudio += frameTicks)
                    if (nextAudio < 2 * 10_000_000L || nextAudio >= 92 * 10_000_000L)
                        writer.WriteAudio(0, aac, nextAudio);
            }
            writer.Finish(1_000_000);
        }
        byte[] file = ms.ToArray();

        // Дорожка звука — вторая: число кадров в её stsz покрывает все 96 с
        var moov = Find(file, "moov");
        int pos = moov.Offset + 8, audioSamples = -1, trak = 0;
        while (pos < moov.Offset + moov.Size)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (System.Text.Encoding.ASCII.GetString(file, pos + 4, 4) == "trak" && ++trak == 2)
            {
                var stsz = Find(file, "mdia/minf/stbl/stsz", pos + 8, pos + size);
                audioSamples = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsz.Offset + 16));
            }
            pos += size;
        }
        double seconds = audioSamples * 1024 / 48000.0;
        Assert.InRange(seconds, 95.89, 95.93);
        var track = Mp4Trim.ReadTracks(Mp4Keyframes.ReadTopLevel(ms, "moov")!).Single(t => t.Audio);
        int resumed = Array.FindIndex(track.Sizes, 100, size => size == 300);
        Assert.InRange(resumed * 1024 / 48000.0, 91.98, 92.03);
    }

    private static List<string> TopLevelTypes(byte[] file)
    {
        var types = new List<string>();
        for (int pos = 0; pos + 8 <= file.Length;)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (size == 1) size = (long)BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(pos + 8));
            if (size < 8) break;
            types.Add(System.Text.Encoding.ASCII.GetString(file, pos + 4, 4));
            pos += (int)size;
        }
        return types;
    }

    private static int CountChildren(byte[] file, int offset, int size, string type)
    {
        int count = 0;
        for (int pos = offset + 8; pos + 8 <= offset + size;)
        {
            int child = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (child < 8) break;
            if (System.Text.Encoding.ASCII.GetString(file, pos + 4, 4) == type) count++;
            pos += child;
        }
        return count;
    }

    /// <summary>Фрагментированная запись без хвоста — как после падения процесса.</summary>
    private static byte[] CrashedRecording(int frames)
    {
        var clip = H264Clip(frames);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], clip[0].Item1)
                     with { FrameRate = 60 };
        var ms = new MemoryStream();
        var writer = new FragmentedMp4Writer(ms, format, []);
        for (int i = 0; i < clip.Count; i++)
            writer.WriteVideo(clip[i].Item1, i * 166_666, i * 166_666, clip[i].Item2);
        return ms.ToArray();   // Finish не зовём: процесс «упал»
    }

    [Fact]
    public void Cancel_before_fragment_indexing_does_not_read_the_input()
    {
        using var source = new MemoryStream(CrashedRecording(400));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => Mp4Defragment.ReadFragmented(source, stop.Token));
        Assert.Equal(0, source.Position);
        Assert.Throws<OperationCanceledException>(() => Mp4Trim.ReadSourceTracks(source, stop.Token, out _));
        Assert.Equal(0, source.Position);
    }

    [Fact]
    public void Truncated_fragment_is_cut_before_conversion()
    {
        byte[] whole = CrashedRecording(400);
        // Обрываем посреди последнего mdat: так файл выглядит после отключения питания
        byte[] cut = whole[..(whole.Length - 1000)];
        string path = Path.Combine(Path.GetTempPath(), $"aura-cut-{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(path, cut);
            Assert.True(Mp4Defragment.ConvertFile(path));
            byte[] file = File.ReadAllBytes(path);
            // moov достижим: обход верхнего уровня доходит до него без выхода за конец
            Assert.Equal(1, CountTopLevel(file, "moov"));
            var moov = Find(file, "moov");
            Assert.True(moov.Offset + moov.Size == file.Length, "оглавление должно быть последним блоком");
            Assert.Equal(0, CountTopLevel(file, "moof"));
        }
        finally { File.Delete(path); }
    }

    // У первого mdat таблица сэмплов в moov, у остальных — собственные moof.
    private static byte[] HybridRecording()
    {
        byte[] source = CrashedRecording(400);
        var video = Assert.Single(Mp4Defragment.ReadFragmented(new MemoryStream(source))!);
        var moov = Find(source, "moov");
        var mvex = Find(source, "moov/mvex");
        var mdat = Find(source, "mdat");
        var first = new Mp4Defragment.TrackIndex();
        int count = video.Index.Chunks[0].Count;
        for (int i = 0; i < count; i++)
            first.Add(video.Index.Sizes[i], video.Index.Durations[i], video.Index.Cts[i], video.Index.Sync.Contains(i + 1));
        first.Chunks.Add((0, count));
        byte[] Header() => Mp4Defragment.BuildMoov([video with { Index = first }], false);
        int size = Header().Length + mvex.Size;
        first.Chunks[0] = (moov.Offset + size + 8L, count);
        var header = Header();
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)size);
        return [..source[..moov.Offset], ..header, ..source[mvex.Offset..(mvex.Offset + mvex.Size)], ..source[mdat.Offset..]];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Vegas_copy_preserves_every_sample_and_leaves_the_source_unchanged(bool hybrid)
    {
        byte[] source = hybrid ? HybridRecording() : CrashedRecording(400);
        var expected = Assert.Single(Mp4Trim.FromFragments(Mp4Defragment.ReadFragmented(new MemoryStream(CrashedRecording(400)))!));
        string dir = Directory.CreateTempSubdirectory("aura-vegas-").FullName;
        try
        {
            string path = Path.Combine(dir, "source.mp4"), target = Path.Combine(dir, "copy.mp4");
            File.WriteAllBytes(path, source);
            Assert.True(Mp4Defragment.ConvertCopy(path, target));
            Assert.Equal(source, File.ReadAllBytes(path));
            using (var copy = File.OpenRead(target))
            {
                var actual = Assert.Single(Mp4Trim.ReadTracks(Mp4Keyframes.ReadTopLevel(copy, "moov")!));
                Assert.Equal(expected.Sizes, actual.Sizes);
                Assert.Equal(expected.Dts, actual.Dts);
                Assert.Equal(expected.Key, actual.Key);
                Assert.Equal(expected.LastDuration, actual.LastDuration);
            }
            byte[] saved = File.ReadAllBytes(target);
            Assert.Throws<IOException>(() => Mp4Defragment.ConvertCopy(path, target));
            Assert.Equal(source, File.ReadAllBytes(path));
            Assert.Equal(saved, File.ReadAllBytes(target));
            Assert.Empty(Directory.GetFiles(dir, "*.converting"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Damaged_initial_index_does_not_destroy_the_original_or_publish_the_tail()
    {
        byte[] source = HybridRecording();
        var offsets = Find(source, "moov/trak/mdia/minf/stbl/stco");
        BinaryPrimitives.WriteUInt32BigEndian(source.AsSpan(offsets.Offset + 16), 16);
        string dir = Directory.CreateTempSubdirectory("aura-bad-index-").FullName;
        try
        {
            string path = Path.Combine(dir, "source.mp4.part");
            File.WriteAllBytes(path, source);
            Assert.Throws<InvalidDataException>(() => Mp4Defragment.ConvertFile(path));
            Assert.Throws<InvalidDataException>(() => Mp4Defragment.RecoverPart(path));
            Assert.Equal(source, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(dir)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Crashed_part_file_is_recovered_not_deleted()
    {
        byte[] cut = CrashedRecording(400)[..^500];
        string dir = Path.Combine(Path.GetTempPath(), $"aura-rec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string part = Path.Combine(dir, "Game 2026-09-28 - 10-00-00.mp4.part");
            File.WriteAllBytes(part, cut);
            string? saved = Mp4Defragment.RecoverPart(part);
            Assert.NotNull(saved);
            Assert.False(File.Exists(part));
            Assert.EndsWith("(восстановлено).mp4", saved);
            byte[] file = File.ReadAllBytes(saved!);
            Assert.True(CountTopLevel(file, "moov") >= 1);

            // Недописанный клип повтора (не фрагментированный) не восстанавливается
            string junk = Path.Combine(dir, "Clip.mp4.part");
            File.WriteAllBytes(junk, new byte[4096]);
            Assert.Null(Mp4Defragment.RecoverPart(junk));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Recovery_suggests_Aura_files_at_each_stage_and_never_replaces_the_original()
    {
        string dir = Directory.CreateTempSubdirectory("aura-copy-").FullName;
        try
        {
            string source = Path.Combine(dir, "test.mp4.part");
            void ExpectCopy()
            {
                byte[] original = File.ReadAllBytes(source);
                using (var stream = File.OpenRead(source)) Assert.True(Mp4Defragment.LooksLikeRecording(stream));
                string? result = Mp4Defragment.RecoverCopy(source, original.Length, File.GetLastWriteTimeUtc(source));
                Assert.NotNull(result);
                Assert.Equal(original, File.ReadAllBytes(source));
                Assert.False(Mp4Defragment.IsFragmented(result));
                Mp4Trim.Verify(result);
            }
            File.WriteAllBytes(source, CrashedRecording(400));
            ExpectCopy();
            Assert.True(Mp4Defragment.ConvertFile(source));
            ExpectCopy();
            var frames = H264Clip(120);
            var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Item1)
                with { FrameRate = 60 };
            using (var stream = File.Create(source))
                Mp4ProgressiveWriter.Write(stream, format, new Frames(frames, 166666), []);
            ExpectCopy();
            Assert.Equal(3, Directory.EnumerateFiles(dir, "*.mp4").Count());
            Assert.Throws<IOException>(() => Mp4Defragment.RecoverCopy(source, 1, File.GetLastWriteTimeUtc(source)));
            using (var active = File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                Assert.Throws<IOException>(() => Mp4Defragment.RecoverCopy(source, active.Length, File.GetLastWriteTimeUtc(source)));
            var junk = new byte[128];
            File.WriteAllBytes(source, junk);
            using (var stream = File.OpenRead(source)) Assert.False(Mp4Defragment.LooksLikeRecording(stream));
            Assert.Null(Mp4Defragment.RecoverCopy(source, junk.Length, File.GetLastWriteTimeUtc(source)));
            Assert.Equal(junk, File.ReadAllBytes(source));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Finished_clip_left_as_part_is_published_not_deleted()
    {
        // Сбой между финализацией и переименованием: готовый обычный MP4 под «.part»
        string dir = Path.Combine(Path.GetTempPath(), $"aura-done-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string done = Path.Combine(dir, "Clip.mp4");
            File.WriteAllBytes(done, CrashedRecording(400));
            Assert.True(Mp4Defragment.ConvertFile(done));
            Assert.False(Mp4Defragment.IsFragmented(done));
            Assert.NotEmpty(Mp4Keyframes.Read(done));

            string part = done + ".part";
            File.Move(done, part);
            Assert.False(Mp4Defragment.IsUnrecoverablePart(part));
            string? saved = Mp4Defragment.RecoverPart(part);
            Assert.NotNull(saved);
            Assert.True(File.Exists(saved));
            Assert.NotEmpty(Mp4Keyframes.Read(saved!));

            string junk = Path.Combine(dir, "Junk.mp4.part");
            File.WriteAllBytes(junk, new byte[4096]);
            Assert.True(Mp4Defragment.IsUnrecoverablePart(junk));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Writer_stops_cleanly_after_write_failure()
    {
        var clip = H264Clip(400);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], clip[0].Item1)
                     with { FrameRate = 60 };
        // Отказ посреди записи: на середине того, что записалось бы целиком
        var stream = new FailingStream(failAfter: CrashedRecording(400).Length / 2);
        var writer = new FragmentedMp4Writer(stream, format, []);
        bool failed = false;
        for (int i = 0; i < clip.Count && !failed; i++)
            try { writer.WriteVideo(clip[i].Item1, i * 166_666, i * 166_666, clip[i].Item2); }
            catch (IOException) { failed = true; }
        Assert.True(failed, "поток должен был отказать");
        stream.Fail = false;
        writer.Finish(166_666);   // не должен ни бросить, ни писать после битых байт
        byte[] file = stream.ToArray();
        var (end, fragments) = Mp4Defragment.CompletePrefix(new MemoryStream(file));
        Assert.Equal(file.Length, end);   // хвост обрезан по целому фрагменту
        Assert.True(fragments >= 1);
    }

    /// <summary>Поток, который отказывает после заданного числа байт (кончилось место).</summary>
    private sealed class FailingStream(long failAfter) : MemoryStream
    {
        public bool Fail = true;
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fail && Position + count > failAfter)
            {
                base.Write(buffer, offset, (int)Math.Max(0, failAfter - Position));
                throw new IOException("На диске недостаточно места");
            }
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }

    private static int CountTopLevel(byte[] file, string type)
    {
        int count = 0;
        for (int pos = 0; pos + 8 <= file.Length;)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (size < 8) break;
            if (System.Text.Encoding.ASCII.GetString(file, pos + 4, 4) == type) count++;
            pos += size;
        }
        return count;
    }

    [Fact]
    public void Large_timescale_rounding_never_produces_zero_durations()
    {
        // 144 кадра/с: сетка 69 444 тика против точных 69 444.4 — нарастающее округление
        // обязано держать каждую длительность ровно в слот, без нулей.
        var format = new Mp4VideoFormat(Mp4VideoCodec.H264, 16, 16, []) { FrameRate = 144 };
        for (int i = 0; i < 1_000_000; i += 997)
            Assert.Equal(1000, format.ToUnits(69_444));
        Assert.Equal(2000, format.ToUnits(2 * 69_444));
    }

    /// <summary>Чужой «.mp4.part» (недокачанный файл) не принимается за запись Aura.</summary>
    [Fact]
    public void RecordingStub_OnlyRightAfterFtyp()
    {
        static byte[] Box(string type, int size)
        {
            var b = new byte[size];
            BinaryPrimitives.WriteUInt32BigEndian(b, (uint)size);
            System.Text.Encoding.ASCII.GetBytes(type, b.AsSpan(4));
            return b;
        }
        string ours = Path.GetTempFileName(), foreign = Path.GetTempFileName(), junk = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(ours, [.. Box("ftyp", 24), .. Box("free", 16), .. Box("moov", 8)]);
            File.WriteAllBytes(foreign, [.. Box("ftyp", 24), .. Box("moov", 8), .. Box("free", 16)]);
            File.WriteAllBytes(junk, [1, 2, 3]);
            Assert.True(Mp4Defragment.HasRecordingStub(ours));
            Assert.False(Mp4Defragment.HasRecordingStub(foreign));
            Assert.False(Mp4Defragment.HasRecordingStub(junk));
        }
        finally { File.Delete(ours); File.Delete(foreign); File.Delete(junk); }
    }
}
