using Aura.Core.Buffering;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Xunit;

namespace InstantReplay.Tests;

public class ReplaySaverTests
{
    private const long FrameTicks = 166_666;
    private static readonly byte[] H264Sps = Convert.FromHexString("6764001facb201405ff2e022000003000200000300f01e306490");
    private static readonly byte[] H264Pps = Convert.FromHexString("68ebc3cb22c0");

    private static byte[] AnnexB(params byte[][] nals)
    {
        var ms = new MemoryStream();
        foreach (var nal in nals) { ms.Write([0, 0, 0, 1]); ms.Write(nal); }
        return ms.ToArray();
    }

    private static byte[] Slice(byte header, int length, byte fill)
    {
        var nal = new byte[length];
        Array.Fill(nal, fill);
        nal[0] = header;
        nal[^1] = 0x80;
        return nal;
    }

    private sealed class FramesSource(List<(byte[] Data, bool Key)> frames, long frameTicks) : IMp4VideoSource
    {
        public int Count => frames.Count;
        public ReadOnlySpan<byte> Data(int i) => frames[i].Data;
        public long Pts(int i) => i * frameTicks;
        public long Dts(int i) => i * frameTicks;
        public bool IsKeyframe(int i) => frames[i].Key;
        public long LastDuration => frameTicks;
    }

    private static List<(byte[] Data, bool Key)> MakeClip(int count)
    {
        var list = new List<(byte[], bool)>(count);
        for (int i = 0; i < count; i++)
        {
            bool key = i % 30 == 0;
            byte[] frame = key
                ? AnnexB(H264Sps, H264Pps, Slice(0x65, 800, (byte)i))
                : AnnexB(Slice(0x41, 250 + i, (byte)i));
            list.Add((frame, key));
        }
        return list;
    }

    [Fact]
    public void Publication_never_overwrites_or_deletes_an_existing_recovery_file()
    {
        var root = Directory.CreateTempSubdirectory();
        string path = Path.Combine(root.FullName, "test.mp4");
        var frames = MakeClip(60);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Data);
        var arena = new ReplayVideoBuffer { MaxDurationTicks = 100_000_000 };
        arena.Allocate(1_000_000, 10);
        for (int i = 0; i < frames.Count; i++)
            arena.Add(new EncodedFrame(frames[i].Data, 0, frames[i].Data.Length, i * FrameTicks, FrameTicks, frames[i].Key));
        using var video = arena.TakeSnapshot(long.MaxValue, out long token);
        arena.Release(); // записываем уже после закрытия конвейера
        File.WriteAllText(path + ".part", "previous recording");
        Assert.ThrowsAny<IOException>(() => ReplaySaver.Save(path, video, format, AudioSnapshot.Empty, []));
        Assert.Equal("previous recording", File.ReadAllText(path + ".part"));
        File.Delete(path + ".part");
        int reports = 0;
        ReplaySaver.Save(path, video, format, AudioSnapshot.Empty, [], _ =>
        {
            reports++;
            throw new InvalidOperationException("Broken progress UI");
        });
        Assert.Equal(1, reports);
        Mp4Trim.Verify(path, 1, 0);
        root.Delete(true);
    }

    [Fact]
    public void Failed_verification_does_not_publish_or_consume_the_source()
    {
        var root = Directory.CreateTempSubdirectory();
        var arena = new ReplayVideoBuffer { MaxDurationTicks = 10 * TimeSpan.TicksPerSecond };
        try
        {
            var frames = MakeClip(60);
            var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Data);
            var aac = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
            string path = Path.Combine(root.FullName, "short.mp4");
            arena.Allocate(1_000_000, 10);
            for (int i = 0; i < frames.Count; i++)
                arena.Add(new EncodedFrame(frames[i].Data, 0, frames[i].Data.Length, i * FrameTicks, FrameTicks, frames[i].Key));
            using (var video = arena.PinReplay(long.MaxValue, long.MaxValue, out long token))
            {
                var half = new AudioSnapshot([new AudioTrackSnapshot(AudioTrackKind.Game,
                    Enumerable.Repeat(new byte[] { 1, 2 }, 23).ToArray(), 0)]);
                Assert.Throws<InvalidDataException>(() => ReplaySaver.Save(path, video, format, half, [(AudioTrackKind.Game, aac)]));
                arena.ReleaseSnapshot(token);
            }
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(path + ".part"));
            using var again = arena.PinReplay(long.MaxValue, long.MaxValue, out long next);
            Assert.Equal(60, again.Count);
            arena.ReleaseSnapshot(next);
        }
        finally { arena.Release(); root.Delete(true); }
    }

    [Fact]
    public void Protection_survives_restart_and_is_case_insensitive()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "protected.txt");
            var protection = new Aura.Core.Storage.ClipProtection(path);
            protection.Set("Видео.mp4", true);
            Assert.True(new Aura.Core.Storage.ClipProtection(path).Contains("видео.MP4"));
            protection.Set("Видео.mp4", false);
            Assert.False(new Aura.Core.Storage.ClipProtection(path).Contains("Видео.mp4"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Prepared_mp4_matches_write_byte_for_byte_and_predicts_exact_total_bytes()
    {
        var frames = MakeClip(60);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Data)
                     with { FrameRate = 60 };
        var aac = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game audio");
        var audioFrames = Enumerable.Range(0, 47).Select(i => new byte[] { 0x21, (byte)i, 0x10 }).ToList();
        var audioInputs = new[] { new Mp4AudioInput(aac, audioFrames, 0) };

        var directMs = new MemoryStream();
        long directBytes = Mp4ProgressiveWriter.Write(directMs, format, new FramesSource(frames, FrameTicks), audioInputs);

        var prepared = Mp4ProgressiveWriter.Prepare(format, new FramesSource(frames, FrameTicks), audioInputs);
        var preparedMs = new MemoryStream();
        long writtenBytes = prepared.WriteTo(preparedMs);

        Assert.Equal(directBytes, prepared.TotalBytes);
        Assert.Equal(prepared.TotalBytes, writtenBytes);
        Assert.Equal(directMs.ToArray(), preparedMs.ToArray());
    }

    [Fact]
    public void Save_preallocates_publishes_atomically_and_leaves_no_part_file()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "AuraTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 5 * 10_000_000L };
        try
        {
            buffer.Allocate(8_000_000, seconds: 5);
            var frames = MakeClip(30);
            for (int i = 0; i < frames.Count; i++)
            {
                var (data, key) = frames[i];
                buffer.Add(new EncodedFrame(data, 0, data.Length, i * FrameTicks, FrameTicks, key));
            }

            using var snapshot = buffer.TakeSnapshot(5 * 10_000_000L, out long token);
            try
            {
                var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], snapshot[0].Span)
                             with { FrameRate = 60 };
                var aac = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
                var audioFrames = Enumerable.Range(0, 24).Select(i => new byte[] { 0x21, (byte)i, 0x10 }).ToList();
                var audio = new AudioSnapshot([new AudioTrackSnapshot(AudioTrackKind.Game, audioFrames, 0)]);
                var tracks = new[] { (AudioTrackKind.Game, aac) };

                // Заранее посчитаем ожидаемый размер тем же Prepare, чтобы убедиться, что файл совпадает байт в байт.
                var expectedPrepared = Mp4ProgressiveWriter.Prepare(
                    format,
                    new FramesSource(frames, FrameTicks),
                    [new Mp4AudioInput(aac, audioFrames, 0)]);

                string target = Path.Combine(tempDir, "clip.mp4");
                string published = ReplaySaver.Save(target, snapshot, format, audio, tracks);

                Assert.Equal(target, published);
                Assert.True(File.Exists(published));
                Assert.False(File.Exists(target + ".part"));
                Assert.Equal(expectedPrepared.TotalBytes, new FileInfo(published).Length);
            }
            finally
            {
                buffer.ReleaseSnapshot(token);
            }
        }
        finally
        {
            buffer.Clear();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Save_picks_next_available_path_when_target_already_exists()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "AuraTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var buffer = new ReplayVideoBuffer { MaxDurationTicks = 5 * 10_000_000L };
        try
        {
            buffer.Allocate(8_000_000, seconds: 5);
            var frames = MakeClip(10);
            for (int i = 0; i < frames.Count; i++)
            {
                var (data, key) = frames[i];
                buffer.Add(new EncodedFrame(data, 0, data.Length, i * FrameTicks, FrameTicks, key));
            }

            using var snapshot = buffer.TakeSnapshot(5 * 10_000_000L, out long token);
            try
            {
                var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], snapshot[0].Span)
                             with { FrameRate = 60 };
                string target = Path.Combine(tempDir, "clip.mp4");
                File.WriteAllText(target, "existing");

                string published = ReplaySaver.Save(target, snapshot, format, AudioSnapshot.Empty, []);

                Assert.NotEqual(target, published);
                Assert.True(File.Exists(published));
                Assert.False(File.Exists(target + ".part"));
                Assert.Equal("existing", File.ReadAllText(target));
            }
            finally
            {
                buffer.ReleaseSnapshot(token);
            }
        }
        finally
        {
            buffer.Clear();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
