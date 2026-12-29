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

    [Fact]
    public void Starting_a_recording_rejects_an_earlier_keyframe_returned_after_subscription()
    {
        string path = Path.Combine(_dir, "start.mp4");
        using var recorder = new ManualRecorder(path, Format, [], FrameTicks) { FirstAllowedPts = FrameTicks };
        Frame(recorder, FrameTicks - 1);
        Assert.Equal(long.MinValue, recorder.LastVideoEndTicks);
        Frame(recorder, FrameTicks);
        Assert.Equal(2 * FrameTicks, recorder.LastVideoEndTicks);
        Assert.True(recorder.Finish().Ok);
    }

    [Fact]
    public void Delayed_writer_opens_the_first_stream_after_the_encoder_has_changed()
    {
        string path = Path.Combine(_dir, "format.mp4");
        var binding = new RecordingFormat(Mp4VideoCodec.H264, 1280, 720, 10);
        byte[] source = KeyFrame.ToArray();
        Assert.True(binding.TryBind(source, KeyFrame));
        using var waiting = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        using var recorder = new ManualRecorder(path, _ =>
        {
            waiting.Set();
            if (!proceed.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return binding.Value;
        }, [], FrameTicks);
        Frame(recorder, 0);
        try
        {
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(5)));
            // У нового энкодера изменился level_idc того же SPS.
            source[7]++;
            Assert.False(binding.TryBind(source, KeyFrame));
            Assert.True(binding.TryBind([], KeyFrame));
            Assert.False(binding.Matches(Mp4VideoCodec.H264, 1920, 1080, 10));
        }
        finally { proceed.Set(); }
        recorder.SealVideo();
        Assert.True(recorder.Finish().Ok);
        using var file = File.OpenRead(path);
        var track = Assert.Single(Mp4Trim.ReadTracks(Mp4Keyframes.ReadTopLevel(file, "moov")!));
        Assert.True(track.Stsd.AsSpan().IndexOf(Format(KeyFrame).DecoderConfig) >= 0);
        Assert.True(track.Stsd.AsSpan().IndexOf(Format(source).DecoderConfig) < 0);
    }

    [Theory]
    [InlineData(15, false)]
    [InlineData(15, true)]
    [InlineData(30, false)]
    [InlineData(30, true)]
    [InlineData(60, true)]
    public void Stop_mid_frame_checks_audio_against_the_click_and_video_against_the_frame(int fps, bool delayed)
    {
        const long second = TimeSpan.TicksPerSecond;
        long period = second / fps, stop = second + TimeSpan.TicksPerMillisecond;
        string path = Path.Combine(_dir, "stop-early.mp4");
        var audio = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
        using var recorder = new ManualRecorder(path, f => Format(f) with { FrameRate = fps },
            [(AudioTrackKind.Game, audio)], period);
        for (int i = 0; i <= fps; i++)
            recorder.OnFrame(new EncodedFrame(KeyFrame, 0, KeyFrame.Length, i * second / fps, period, true));
        if (delayed) recorder.LimitVideoThrough(second, stop);
        for (int packet = 0; packet < 54; packet++)
            recorder.OnAudio(AudioTrackKind.Game, [0x21, 0x11], packet * 1024L * second / 48000);
        if (!delayed) recorder.LimitVideoThrough(second, stop);
        recorder.SealVideo();
        Assert.Equal(stop, recorder.LastAudioEndTicks);
        var result = recorder.Finish();
        Assert.True(result.Ok && result.Error == null, result.Error);
        var recording = Mp4Recording.Inspect(path);
        Assert.Equal(fps + 1, recording.Frames);
        Assert.InRange(Assert.Single(recording.Audio).End, 1.001, 1.023);
        Assert.InRange(recording.Video.End, 1 + 1.0 / fps - 0.002, 1 + 1.0 / fps + 0.002);
    }

    [Fact]
    public void Stop_cuts_the_decode_sequence_at_the_first_disallowed_reference()
    {
        string path = Path.Combine(_dir, "stop.mp4");
        using var recorder = new ManualRecorder(path, Format, [], FrameTicks);
        Frame(recorder, 0);
        long limit = recorder.LimitVideoThrough(5 * FrameTicks, 6 * FrameTicks);
        Assert.Equal(5 * FrameTicks, limit);
        Assert.Equal(limit, recorder.LimitVideoThrough(7 * FrameTicks, 8 * FrameTicks));
        long dts = 0;
        foreach (int i in new[] { 3, 1, 2, 6, 4, 5, 9 })
            recorder.OnFrame(new EncodedFrame(KeyFrame, 0, KeyFrame.Length, i * FrameTicks, FrameTicks, false,
                ++dts * FrameTicks));
        Assert.Equal(4 * FrameTicks, recorder.LastVideoEndTicks);
        recorder.SealVideo();
        Assert.True(recorder.Finish().Ok);
        Mp4Trim.Verify(path, 0.4, 0);
    }

    [Fact]
    public void One_hour_without_video_stops_both_tracks_at_a_bounded_lead()
    {
        using var output = new MemoryStream();
        var format = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
        using var writer = new FragmentedMp4Writer(output, Format(KeyFrame), [format, format]);
        writer.WriteVideo(KeyFrame, 0, 0, true);
        byte[] game = new byte[512], mic = new byte[341];
        long plateau = 0;
        for (long pts = 0; pts < TimeSpan.TicksPerHour; pts += ReplayAudioBuffer.FrameTicks)
        {
            writer.WriteAudio(0, game, pts);
            writer.WriteAudio(1, mic, pts);
            if (pts < FragmentedMp4Writer.MaxAudioLeadTicks) Assert.False(writer.VideoStalled);
            if (writer.VideoStalled && plateau == 0) plateau = writer.BufferedBytes;
        }
        Assert.True(writer.VideoStalled);
        Assert.InRange(plateau, 1, 2 << 20);
        Assert.Equal(plateau, writer.BufferedBytes);
        writer.Finish(FrameTicks);
        Assert.True(writer.HasCompleteVideoFragment);
        Assert.Equal(FrameTicks, writer.DurationTicks);
    }

    [Fact]
    public void Stalled_writer_reports_once_and_seals_the_last_picture()
    {
        string file = Path.Combine(_dir, "interrupted.mp4");
        var format = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
        using var recorder = new ManualRecorder(file, Format, [(AudioTrackKind.Game, format)], FrameTicks);
        using var interrupted = new ManualResetEventSlim();
        int events = 0;
        recorder.VideoInterrupted += () => throw new InvalidOperationException("Bad subscriber");
        recorder.VideoInterrupted += () => { Interlocked.Increment(ref events); interrupted.Set(); };
        Frame(recorder, 0);
        for (int i = 0; i < 180; i++)
            recorder.OnAudio(AudioTrackKind.Game, [1, 2], i * ReplayAudioBuffer.FrameTicks);
        Assert.True(interrupted.Wait(TimeSpan.FromSeconds(5)));
        Frame(recorder, TimeSpan.TicksPerHour);
        Assert.Equal(FrameTicks, recorder.LastVideoEndTicks);
        Assert.Equal(1, events);
        Assert.True(recorder.QueuedBytes > 0);
        Assert.True(recorder.Finish().Ok);
        Assert.Equal(0, recorder.QueuedBytes);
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
    public void Discard_reports_locked_temp_file_and_never_touches_existing_destination()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows запрещает удаление без FileShare.Delete.
        string file = Path.Combine(_dir, "discard.mp4");
        File.WriteAllText(file, "existing");
        using var opened = new ManualResetEventSlim();
        using var recorder = new ManualRecorder(file, Format, [], FrameTicks, path =>
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            opened.Set();
            return stream;
        });
        Frame(recorder, 0);
        Assert.True(opened.Wait(TimeSpan.FromSeconds(5)));
        using var reader = File.Open(file + ".part", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        recorder.Discard();
        var result = recorder.Finish();
        Assert.False(result.Ok);
        Assert.Contains(file + ".part", result.Error);
        Assert.True(File.Exists(file + ".part"));
        Assert.Equal("existing", File.ReadAllText(file));
    }

    [Fact]
    public void Interrupted_writer_notifies_other_subscribers_after_one_throws()
    {
        string file = Path.Combine(_dir, "occupied.mp4");
        File.WriteAllText(file + ".part", "other writer");
        using var signaled = new ManualResetEventSlim();
        using var recorder = new ManualRecorder(file, Format, [], FrameTicks);
        recorder.Faulted += _ => throw new InvalidOperationException("Bad subscriber");
        recorder.Faulted += _ => signaled.Set();
        Frame(recorder, 0);
        Assert.True(signaled.Wait(TimeSpan.FromSeconds(5)));
        var result = recorder.Finish();
        Assert.False(result.Ok);
        Assert.Equal("other writer", File.ReadAllText(file + ".part"));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Closing_error_returns_partial_result_for_a_verified_and_released_file()
    {
        string file = Path.Combine(_dir, "flush.mp4");
        using var recorder = new ManualRecorder(file, Format, [], FrameTicks, path => new FailOnClose(path));
        Frame(recorder, 0);
        var result = recorder.Finish();
        Assert.Equal(ManualRecorder.PublicationStatus.Partial, result.Status);
        Assert.Contains("simulated close error", result.Error);
        using var check = File.Open(Assert.Single(result.Files), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(check.Length > 0);
    }

    private sealed class FailOnClose(string path) : FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException("simulated close error");
        }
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Missing_half_of_audio_or_second_track_is_reported_as_partial(bool head, bool missing)
    {
        string path = Path.Combine(_dir, "partial.mp4");
        var format = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 192000, "Game");
        using var recorder = new ManualRecorder(path, Format,
            missing ? [(AudioTrackKind.Game, format), (AudioTrackKind.Mic, format)] :
                      [(AudioTrackKind.Game, format)], FrameTicks);
        long audio = 0;
        for (int i = 0; i < 80; i++)
        {
            Frame(recorder, i * FrameTicks);
            while (audio < (i + 1) * FrameTicks)
            {
                if (missing || head == (audio >= 40 * FrameTicks))
                    recorder.OnAudio(AudioTrackKind.Game, [0x21, 0x11], audio);
                audio += ReplayAudioBuffer.FrameTicks;
            }
        }
        recorder.SealVideo();
        var result = recorder.Finish();
        Assert.Equal(ManualRecorder.PublicationStatus.Partial, result.Status);
        Assert.True(File.Exists(path));
        Assert.Equal(8, result.Seconds);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.Verify(path, 8, missing ? 2 : 1));
        if (head && !missing)
            Mp4Recording.Inspect(path).Require(8, 1, 80, [new PresentationInterval(4, 8)]);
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
