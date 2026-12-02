using System.Buffers.Binary;
using Aura.Core.Saving.Mp4;
using Aura.Core.Tools;
using Xunit;

namespace InstantReplay.Tests;

public class VideoSyncTimingTests : IDisposable
{
    private static readonly byte[] Sps = Convert.FromHexString("6764001facb201405ff2e022000003000200000300f01e306490");
    private static readonly byte[] Pps = Convert.FromHexString("68ebc3cb22c0");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aura-sync-test-" + Guid.NewGuid().ToString("N"));

    public VideoSyncTimingTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class VideoFrames(int count, long stepTicks = 166_666) : IMp4VideoSource
    {
        private readonly byte[] _key = [0, 0, 0, 1, .. Sps, 0, 0, 0, 1, .. Pps, 0, 0, 0, 1, 0x65, 0x88, 0x80];
        private readonly byte[] _delta = [0, 0, 0, 1, 0x41, 0x9A, 0x80];
        public int Count => count;
        public ReadOnlySpan<byte> Data(int i) => i % 60 == 0 ? _key : _delta;
        public long Pts(int i) => i * stepTicks;
        public long Dts(int i) => i * stepTicks;
        public bool IsKeyframe(int i) => i % 60 == 0;
        public long LastDuration => stepTicks;
    }

    [Fact]
    public void ShouldApplyEmptyEdit_detects_stripped_elst()
    {
        Assert.False(VideoSyncTiming.ShouldApplyEmptyEdit(5.0, 0.002, 5.0));
        // Windows вернула длительность медиа (4.0), проигнорировав пустой отрезок 1.5 с:
        Assert.True(VideoSyncTiming.ShouldApplyEmptyEdit(4.0, 1.5, 4.0));
        // Windows сама включила пустой отрезок (5.5 = 1.5 + 4.0):
        Assert.False(VideoSyncTiming.ShouldApplyEmptyEdit(5.5, 1.5, 4.0));
    }

    [Fact]
    public void MapAudioWindow_handles_elst_offsets_and_trims()
    {
        // 1) Обычный клип без сдвига
        var normal = VideoSyncTiming.MapAudioWindow(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.Zero,
            TimeSpan.FromSeconds(5), trackOffsetSeconds: 0);
        Assert.Equal(new VideoSyncTiming.WindowsAudioTrim(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.Zero), normal);

        // 2) Полный клип 6 с со сдвигом звука +2 с (дорожка 4 с)
        var fullDelayed = VideoSyncTiming.MapAudioWindow(
            TimeSpan.Zero, TimeSpan.FromSeconds(6), TimeSpan.Zero,
            TimeSpan.FromSeconds(4), trackOffsetSeconds: 2.0);
        Assert.Equal(new VideoSyncTiming.WindowsAudioTrim(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(2)), fullDelayed);

        // 3) Вырезка полностью до старта звука -> null
        var beforeStart = VideoSyncTiming.MapAudioWindow(
            TimeSpan.Zero, TimeSpan.FromSeconds(1.5), TimeSpan.Zero,
            TimeSpan.FromSeconds(4), trackOffsetSeconds: 2.0);
        Assert.Null(beforeStart);

        // 4) Вырезка пересекает границу elst (1.0 .. 5.0 при сдвиге 2.0)
        var crossing = VideoSyncTiming.MapAudioWindow(
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.Zero,
            TimeSpan.FromSeconds(4), trackOffsetSeconds: 2.0);
        Assert.Equal(new VideoSyncTiming.WindowsAudioTrim(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), crossing);

        // 5) Вырезка внутри звука после elst (2.5 .. 4.5 при сдвиге 2.0)
        var inside = VideoSyncTiming.MapAudioWindow(
            TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(4.5), TimeSpan.Zero,
            TimeSpan.FromSeconds(4), trackOffsetSeconds: 2.0);
        Assert.Equal(new VideoSyncTiming.WindowsAudioTrim(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1.5), TimeSpan.Zero), inside);

        // 6) Отвязанный звук с Position = 0.75 с и сдвигом elst = 1.0 с
        var detached = VideoSyncTiming.MapAudioWindow(
            TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(3.0), TimeSpan.FromSeconds(0.75),
            TimeSpan.FromSeconds(3.0), trackOffsetSeconds: 1.0);
        Assert.Equal(new VideoSyncTiming.WindowsAudioTrim(TimeSpan.Zero, TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(1.25)), detached);
    }

    [Fact]
    public void MapVideoWindow_handles_leading_black_and_trim()
    {
        Assert.Null(VideoSyncTiming.MapVideoWindow(TimeSpan.Zero, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(3), 1.0));

        var crossing = VideoSyncTiming.MapVideoWindow(
            TimeSpan.Zero, TimeSpan.FromSeconds(3.0), TimeSpan.FromSeconds(3.0), videoEmptySeconds: 1.0);
        Assert.Equal(new VideoSyncTiming.WindowsVideoTrim(TimeSpan.FromSeconds(1.0), TimeSpan.Zero, TimeSpan.FromSeconds(1.0)), crossing);

        var after = VideoSyncTiming.MapVideoWindow(
            TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3.5), TimeSpan.FromSeconds(3.0), videoEmptySeconds: 1.0);
        Assert.Equal(new VideoSyncTiming.WindowsVideoTrim(TimeSpan.Zero, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.5)), after);
    }

    [Fact]
    public void Ffmpeg_filter_builders_preserve_timestamps_and_pad_gaps()
    {
        string same0 = VideoSyncTiming.BuildFfmpegSameInputAudioFilter(0, 1, 0, 10.5);
        Assert.Equal("[0:a:1]atrim=start=0:end=10.5", same0);
        Assert.DoesNotContain("STARTPTS", same0);

        string sameOffset = VideoSyncTiming.BuildFfmpegSameInputAudioFilter(1, 0, 2.25, 8.75);
        Assert.Equal("[1:a:0]atrim=start=2.25:end=8.75,asetpts=PTS-2.25/TB", sameOffset);
        Assert.DoesNotContain("STARTPTS", sameOffset);

        string extra = VideoSyncTiming.BuildFfmpegExtraAudioFilter(2, 0, 5.5);
        Assert.Equal("[2:a:0]atrim=start=0:end=5.5", extra);
        Assert.DoesNotContain("STARTPTS", extra);

        string post = VideoSyncTiming.BuildFfmpegAudioPostFilter(0.8, 150);
        Assert.Equal("volume=0.8,aresample=48000:async=1:first_pts=0,aformat=channel_layouts=stereo,adelay=150:all=1", post);

        string postNoDelay = VideoSyncTiming.BuildFfmpegAudioPostFilter(1.0, 0);
        Assert.Equal("volume=1,aresample=48000:async=1:first_pts=0,aformat=channel_layouts=stereo", postNoDelay);

        string video = VideoSyncTiming.BuildFfmpegVideoFilter(0, "scale=1280:720,", "59.94");
        Assert.Equal("[0:v:0]scale=1280:720,setsar=1,format=yuv420p,fps=59.94:start_time=0", video);
        Assert.DoesNotContain("STARTPTS", video);
    }

    [Fact]
    public void FormatVlcFps_clamps_and_uses_invariant_culture()
    {
        Assert.Equal("60", VideoSyncTiming.FormatVlcFps(60));
        Assert.Equal("59.94", VideoSyncTiming.FormatVlcFps(59.94));
        Assert.Equal("30", VideoSyncTiming.FormatVlcFps(double.NaN));
        Assert.Equal("120", VideoSyncTiming.FormatVlcFps(240));
        Assert.Equal("1", VideoSyncTiming.FormatVlcFps(0.2));
    }

    [Fact]
    public void ReadTrackTimings_reads_elst_empty_edit_and_audio_stts_gaps()
    {
        var videoFormat = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], new VideoFrames(1).Data(0)) with { FrameRate = 60 };
        var audioFormat = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
        var audioFrames = Enumerable.Range(0, 120).Select(i => new byte[] { 0x21, (byte)i, 0x10, 1 }).ToList();

        string elstPath = Path.Combine(_dir, "elst.mp4");
        using (var fs = File.Create(elstPath))
        {
            Mp4ProgressiveWriter.Write(fs, videoFormat, new VideoFrames(240),
                [new Mp4AudioInput(audioFormat, audioFrames, 15_000_000)]); // +1.5 с
        }

        var timings = Mp4Trim.ReadTrackTimings(elstPath);
        Assert.Equal(2, timings.Count);
        Assert.False(timings[0].Audio);
        Assert.Equal(0, timings[0].EmptySeconds, 3);
        Assert.Equal(4.0, timings[0].MediaDurationSeconds, 2);

        Assert.True(timings[1].Audio);
        Assert.Equal(1.5, timings[1].EmptySeconds, 2);
        Assert.InRange(timings[1].MediaDurationSeconds, 2.5, 2.6);
        Assert.False(timings[1].HasGaps);

        // Имитируем разрыв внутри аудиодорожки: патч stts для 120 сэмплов,
        // где у 50-го сэмпла длительность 48000 (1 с тишины) вместо 1024.
        byte[] raw = File.ReadAllBytes(elstPath);
        byte[] patched = PatchSecondTrackSttsWithGap(raw, 50, 48000);
        string gapPath = Path.Combine(_dir, "gap.mp4");
        File.WriteAllBytes(gapPath, patched);

        var gapTimings = Mp4Trim.ReadTrackTimings(gapPath);
        Assert.Equal(2, gapTimings.Count);
        Assert.True(gapTimings[1].HasGaps);
    }

    private static byte[] PatchSecondTrackSttsWithGap(byte[] file, int gapAtSample, uint gapDuration)
    {
        // Находим второй trak внутри moov (moov стоит перед mdat) и меняем его stts,
        // сдвигая chunk offsets (stco) на разницу размеров moov.
        int moovPos = FindBox(file, 0, file.Length, "moov");
        int moovSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(moovPos));
        int trak1 = FindBox(file, moovPos + 8, moovPos + moovSize, "trak");
        int trak1Size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(trak1));
        int trak2 = FindBox(file, trak1 + trak1Size, moovPos + moovSize, "trak");
        int trak2Size = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(trak2));
        int mdia = FindBox(file, trak2 + 8, trak2 + trak2Size, "mdia");
        int mdiaSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(mdia));
        int minf = FindBox(file, mdia + 8, mdia + mdiaSize, "minf");
        int minfSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(minf));
        int stbl = FindBox(file, minf + 8, minf + minfSize, "stbl");
        int stblSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stbl));
        int stts = FindBox(file, stbl + 8, stbl + stblSize, "stts");
        int sttsSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stts));

        // 120 сэмплов: [gapAtSample x 1024], [1 x gapDuration], [120 - gapAtSample - 1 x 1024]
        var w = new BoxWriter();
        w.BeginFull("stts", 0, 0);
        w.U32(3);
        w.U32((uint)gapAtSample); w.U32(1024);
        w.U32(1); w.U32(gapDuration);
        w.U32((uint)(120 - gapAtSample - 1)); w.U32(1024);
        w.End();
        byte[] newStts = w.ToArray();
        int diff = newStts.Length - sttsSize;

        var result = new byte[file.Length + diff];
        Buffer.BlockCopy(file, 0, result, 0, stts);
        Buffer.BlockCopy(newStts, 0, result, stts, newStts.Length);
        Buffer.BlockCopy(file, stts + sttsSize, result, stts + newStts.Length, file.Length - (stts + sttsSize));

        foreach (int pos in new[] { moovPos, trak2, mdia, minf, stbl })
        {
            uint old = BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(pos));
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(pos), (uint)(old + diff));
        }

        // Обновляем stco у обоих треков в новом moov на +diff
        int newMoovSize = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(moovPos));
        int tPos = moovPos + 8;
        while (tPos + 8 <= moovPos + newMoovSize)
        {
            int sz = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(tPos));
            if (System.Text.Encoding.ASCII.GetString(result, tPos + 4, 4) == "trak")
            {
                int tMdia = FindBox(result, tPos + 8, tPos + sz, "mdia");
                int tMinf = FindBox(result, tMdia + 8, tMdia + (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(tMdia)), "minf");
                int tStbl = FindBox(result, tMinf + 8, tMinf + (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(tMinf)), "stbl");
                int stco = FindBox(result, tStbl + 8, tStbl + (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(tStbl)), "stco");
                int count = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(stco + 12));
                for (int i = 0; i < count; i++)
                {
                    int offPos = stco + 16 + i * 4;
                    uint off = BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(offPos));
                    BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(offPos), (uint)(off + diff));
                }
            }
            tPos += sz;
        }
        return result;
    }

    private static int FindBox(byte[] buf, int start, int end, string type)
    {
        int pos = start;
        while (pos + 8 <= end)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos));
            if (System.Text.Encoding.ASCII.GetString(buf, pos + 4, 4) == type) return pos;
            pos += size;
        }
        throw new InvalidOperationException("Box not found: " + type);
    }
}
