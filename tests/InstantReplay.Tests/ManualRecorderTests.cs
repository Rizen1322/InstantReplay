using Aura.Core.Buffering;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ManualRecorderTests : IDisposable
{
    private const long FrameTicks = 1_000_000;
    private static readonly byte[] KeyFrame = CreateKeyFrame();
    private readonly string _dir = Directory.CreateTempSubdirectory("aura-recorder-").FullName;

    private static byte[] CreateKeyFrame()
    {
        byte[] prefix = Convert.FromHexString("000000016764001facb201405ff2e022000003000200000300f01e3064900000000168ebc3cb22c00000000165");
        var frame = new byte[8192];
        frame.AsSpan().Fill(0x80);
        prefix.CopyTo(frame, 0);
        return frame;
    }

    private static Mp4VideoFormat Format(byte[] keyframe) =>
        Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1280, 720, [], keyframe) with { FrameRate = 10 };

    private static void Frame(ManualRecorder recorder, long pts) =>
        recorder.OnFrame(new EncodedFrame(KeyFrame, 0, KeyFrame.Length, pts, FrameTicks, true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Encode_file_probe_publishes_only_after_validation(bool valid)
    {
        string path = Path.Combine(_dir, "probe.mp4");
        int headers = 0;
        using (var output = new Aura.Core.Diagnostics.EncodeFileRecording(path, Aura.Core.Settings.VideoCodec.H264,
                   1280, 720, 10, () => { headers++; return null; }))
        {
            for (int i = 0; i < 40; i++)
                output.OnFrame(new EncodedFrame(KeyFrame, 0, KeyFrame.Length, i * FrameTicks, FrameTicks, true));
            if (valid) output.Complete();
        }
        Assert.Equal(1, headers);
        Assert.Equal(valid, File.Exists(path));
        Assert.False(File.Exists(path + ".part"));
    }

    [Theory]
    [InlineData(false, 1400)] // Заголовок + неполный первый фрагмент, больше старого порога 1024.
    [InlineData(true, 10000)] // Первый фрагмент цел, второй рвётся при Finish.
    public void Publishes_only_if_a_complete_video_fragment_survived(bool firstSurvives, long failAt)
    {
        string file = Path.Combine(_dir, "clip.mp4");
        using var recorder = new ManualRecorder(file, Format, [], FrameTicks, path => new FailAfter(path, failAt));
        Frame(recorder, 0);
        if (firstSurvives) Frame(recorder, 2 * TimeSpan.TicksPerSecond);
        recorder.SealVideo();
        var result = recorder.Finish();

        Assert.Equal(firstSurvives, result.Ok);
        Assert.Equal(firstSurvives, File.Exists(file));
        Assert.NotNull(result.Error);
        Assert.False(File.Exists(file + ".part"));
        if (firstSurvives)
        {
            using var stream = File.OpenRead(Assert.Single(result.Files));
            var (end, fragments) = Mp4Defragment.CompletePrefix(stream);
            Assert.Equal(1, fragments);
            Assert.Equal(stream.Length, end);
        }
        else Assert.Empty(result.Files);
    }

    [Fact]
    public void Short_header_write_restores_playable_fragmented_recording()
    {
        string file = Path.Combine(_dir, "header.mp4");
        FailHeaderOnce? stream = null;
        using var recorder = new ManualRecorder(file, Format, [], FrameTicks, path => stream = new FailHeaderOnce(path));
        Frame(recorder, 0);
        recorder.SealVideo();
        var result = recorder.Finish();

        Assert.True(stream?.Failed);
        Assert.True(result.Ok);
        Assert.NotNull(result.Error);
        string published = Assert.Single(result.Files);
        Assert.True(Mp4Defragment.IsFragmented(published));
        using var check = File.OpenRead(published);
        Assert.Equal(1, Mp4Defragment.CompletePrefix(check).Fragments);
    }

    [Fact]
    public void Rejected_frame_does_not_extend_cutoff_and_already_queued_audio_is_trimmed()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        string file = Path.Combine(_dir, "queue.mp4");
        var format = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
        using var recorder = new ManualRecorder(file, frame =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return Format(frame);
        }, [(AudioTrackKind.Game, format)], FrameTicks);
        try
        {
            Frame(recorder, 0);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            // Один кадр AAC в пределах видео и полный буфер кадров за пределами видео.
            recorder.OnAudio(AudioTrackKind.Game, [1, 2], 0);
            for (int i = 0; i < 2048; i++)
                recorder.OnAudio(AudioTrackKind.Game, [3, 4], 5 * TimeSpan.TicksPerSecond + i * ReplayAudioBuffer.FrameTicks);
            Frame(recorder, 20 * TimeSpan.TicksPerSecond);
            Assert.Equal(FrameTicks, recorder.LastVideoEndTicks);
            recorder.SealVideo();
            Frame(recorder, 30 * TimeSpan.TicksPerSecond);
            Assert.Equal(FrameTicks, recorder.LastVideoEndTicks);
        }
        finally { release.Set(); }

        var result = recorder.Finish();
        Assert.True(result.Ok);
        Assert.Contains("видеокадров — 1", result.Error);
        Assert.Contains("пакетов AAC", result.Error);
        Assert.Equal(0, recorder.QueuedBytes);
        Assert.True(Mp4Defragment.IsCompleteProgressive(file));
        // В итоговом MP4 только первые 2 байта AAC должны остаться в таблице сэмплов.
        byte[] bytes = File.ReadAllBytes(file);
        int audioStsz = bytes.AsSpan().LastIndexOf("stsz"u8);
        Assert.True(audioStsz >= 0);
        Assert.Equal(1u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(audioStsz + 12)));
    }

    [Fact]
    public void Duration_is_media_time_and_verifier_rejects_missing_track_and_truncation()
    {
        string path = Path.Combine(_dir, "duration.mp4");
        using var recorder = new ManualRecorder(path, Format, [], FrameTicks);
        for (int i = 0; i < 50; i++) Frame(recorder, (50 + i) * FrameTicks);
        recorder.SealVideo();
        Assert.Equal(5, recorder.Finish().Seconds);
        Mp4Trim.Verify(path, 5, 0);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Verify(path, 5, 1));
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Verify(path, 15, 0));
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length / 2);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Verify(path));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class FailHeaderOnce(string path) : FileStream(path, FileMode.Create, FileAccess.ReadWrite)
    {
        public bool Failed { get; private set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (!Failed && count == 16 && Position < 128 && buffer.AsSpan(offset + 4, 4).SequenceEqual("mdat"u8))
            {
                Failed = true;
                base.Write(buffer, offset, 5);
                throw new IOException("Simulated short MP4 header write");
            }
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }

    private sealed class FailAfter(string path, long limit) : FileStream(path, FileMode.Create, FileAccess.ReadWrite)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count <= limit) { base.Write(buffer, offset, count); return; }
            int prefix = (int)Math.Max(0, limit - Position);
            if (prefix != 0) base.Write(buffer, offset, prefix);
            throw new IOException("Simulated short write");
        }

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);
    }
}
