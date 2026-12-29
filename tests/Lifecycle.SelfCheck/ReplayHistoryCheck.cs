using System.Diagnostics;
using System.IO;
using System.Reflection;
using Aura.Core.Buffering;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Aura.Core.Storage;
using Vortice.MediaFoundation;

// AAC и видео из tests/ReplaySoak.SelfCheck/history.py. Сеанс без устройств.
internal static class ReplayHistoryCheck
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(string root)
    {
        MediaFactory.MFStartup();
        try { await RunSession(Path.GetFullPath(root)); }
        finally { MediaFactory.MFShutdown(); }
    }

    private static async Task RunSession(string root)
    {
        string output = Directory.CreateDirectory(Path.Combine(root, "history")).FullName;
        using var settings = new SettingsManager(root);
        var s = settings.Current;
        s.SaveRootPath = output;
        s.GroupByGame = false;
        s.ReplayLengthSeconds = 180;
        s.CaptureGameAudio = s.CaptureMicrophone = true;
        s.TrackMode = AudioTrackMode.Separate;
        using var storage = new StorageManager(settings);
        using var engine = new ReplayEngine(settings, storage, () => []);
        var type = typeof(ReplayEngine);
        T Get<T>(string name) => (T)type.GetField(name, Fields)!.GetValue(engine)!;
        void Set(string name, object value) => type.GetField(name, Fields)!.SetValue(engine, value);
        var audio = Get<ReplayAudioBuffer>("_audioBuffer");
        var video = Get<ReplayVideoBuffer>("_videoBuffer");
        var game = ReadAudio(Path.Combine(root, "game.aac"));
        var mic = ReadAudio(Path.Combine(root, "mic.aac"));
        var formats = new Dictionary<AudioTrackKind, Mp4AudioFormat>
        {
            [AudioTrackKind.Game] = new(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 128000, "Game"),
            [AudioTrackKind.Mic] = new(48000, 1, Mp4AudioFormat.AacLcConfig(48000, 1), 96000, "Mic")
        };
        Set("_audioFormatsAfterStop", formats);
        long start = (long)(Stopwatch.GetTimestamp() * ((double)Second / Stopwatch.Frequency)) - 194 * Second;
        Get<ClipGameHistory>("_gameHistory").Observe(start, "Synthetic", 200 * Second);
        video.MaxDurationTicks = audio.MaxDurationTicks = 180 * Second;
        video.Allocate(6_000_000, 180);
        Set("_state", EngineState.Running);
        Set("_pipelineOpen", true);
        int failures = 0, success = 0;
        engine.SaveFailed += reason => { failures++; Console.WriteLine(reason); };
        engine.ReplaySaved += (_, _) => success++;
        engine.RecordingPartSaved += _ => success++;
        try
        {
            Feed("source", VideoCodec.H264, 640, 360, 180, split: true);
            Feed("second", VideoCodec.HEVC, 640, 360, 4, split: true);
            Feed("third", VideoCodec.HEVC, 960, 540, 10, split: false);
            // Существующий обычный файл вместо папки. Никаких дисков за пределами стенда.
            string blocked = Path.Combine(root, "blocked");
            File.WriteAllText(blocked, "fixture");
            s.SaveRootPath = blocked;
            engine.SaveReplay(engine.CaptureSaveRequest(resetAfterSave: true), 30);
            await Get<Task>("_saveTask").WaitAsync(TimeSpan.FromSeconds(20));
            if (success != 0 || failures != 3 || File.ReadAllText(blocked) != "fixture")
                throw new InvalidDataException($"I/O failure expected for three segments: {failures} errors, {success} saved");
            s.SaveRootPath = output;
            // Моделируем 5 с, пока «Применить» держит _lifecycle. Захват продолжает
            // добавлять кадры. Команда должна срезать обе эпохи формата на момент запроса.
            var previous = Get<Task>("_saveTask");
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var busy = Task.Run(() =>
            {
                lock (Get<object>("_lifecycle"))
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("SaveReplay blocked the caller");
                }
            });
            try
            {
                if (!entered.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Lifecycle was not locked");
                var request = engine.CaptureSaveRequest(resetAfterSave: true);
                engine.SaveReplay(request, 30);
                if (Get<int>("_deferredSaves") != 1) throw new Exception("Save did not enter the restart queue");
                Feed("third", VideoCodec.HEVC, 960, 540, 5, split: false, append: true);
                await Task.Delay(TimeSpan.FromSeconds(5));
                if (video.LatestDts <= request.ThroughDts || !ReferenceEquals(Get<Task>("_saveTask"), previous))
                    throw new Exception("Post-request frames not added or save bypassed lifecycle lock");
            }
            finally
            {
                release.Set();
                await busy;
            }
            if (!SpinWait.SpinUntil(() => Get<int>("_deferredSaves") == 0, TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Deferred save failed to run");
            await Get<Task>("_saveTask").WaitAsync(TimeSpan.FromSeconds(20));
            if (success != 3 || failures != 3 || Directory.GetFiles(output, "*.mp4").Length != 3)
                throw new InvalidDataException($"Retry expected three segments: {failures} errors, {success} saved");
            using var remaining = video.PinReplay(long.MaxValue, long.MaxValue, out long token);
            try
            {
                if (remaining.Count != 300 || !remaining[0].IsKeyframe || Get<bool>("_hasRescuedParts"))
                    throw new InvalidDataException("Replay reset must retain only the five new seconds");
            }
            finally { video.ReleaseSnapshot(token); }
            Console.WriteLine("PASS: failed all destinations, retried all three segments with 5 s of newer frames behind the lifecycle lock");
        }
        finally
        {
            Set("_state", EngineState.Stopped);
            Set("_pipelineOpen", false);
            video.Release();
            audio.Release();
        }

        void Feed(string name, VideoCodec codec, int width, int height, int seconds, bool split, bool append = false)
        {
            Set("_bufferCodec", codec);
            Set("_bufferWidth", width);
            Set("_bufferHeight", height);
            Set("_bufferFps", 60);
            if (!append)
            {
                audio.Allocate(180, true, true);
                audio.NoteSourceChange(start);
            }
            for (int i = 0; i * 1024 < seconds * 48000; i++)
            {
                long pts = start + i * 1024L * Second / 48000;
                audio.Add(AudioTrackKind.Game, game[i % game.Length], pts);
                audio.Add(AudioTrackKind.Mic, mic[i % mic.Length], pts);
            }
            byte[] data = File.ReadAllBytes(Path.Combine(root, name + (codec == VideoCodec.H264 ? ".h264" : ".hevc")));
            int offset = 0;
            var packets = File.ReadLines(Path.Combine(root, name + ".csv")).Select(line =>
            {
                var fields = line.Split(',');
                int size = int.Parse(fields[0]);
                offset += size;
                return (Start: offset - size, Length: size, Key: fields[1].Contains('K'));
            }).ToArray();
            if (data.Length != offset) throw new InvalidDataException("Packet offsets do not cover the source");
            for (int i = 0; i < seconds * 60; i++)
            {
                var packet = packets[i % packets.Length];
                long pts = start + i * Second / 60;
                video.Add(new EncodedFrame(data, packet.Start, packet.Length, pts,
                    start + (i + 1L) * Second / 60 - pts, packet.Key));
            }
            if (name == "second")
            {
                // Отказ повторного открытия после смены битрейта. Реальный переход
                // Recovering → Stop с сохранением, затем имитация нового входа.
                Set("_state", EngineState.Recovering);
                type.GetMethod("StopForRebuildLocked", Fields)!.Invoke(engine, [false]);
                if (engine.State != EngineState.Stopped) throw new Exception("Previous pipeline survived full stop");
                video.Allocate(6_000_000, 180);
                Set("_state", EngineState.Running);
                Set("_pipelineOpen", true);
                Set("_audioFormatsAfterStop", formats);
            }
            else if (split)
            {
                // Changing the track selection and restarting the encoder can race the first IDR.
                // The old two-track part must not inherit MicOnly, even across a second restart.
                type.GetMethod("StopLocked", Fields)!.Invoke(engine, [PipelineStopIntent.CaptureRestart]);
                var previous = s.TrackMode;
                var encoder = new VideoEncoder();
                var session = new PipelineSession(2) { Encoder = encoder };
                Set("_pipeline", session);
                try
                {
                    s.TrackMode = AudioTrackMode.MicOnly;
                    s.Codec = codec;
                    s.Fps = 60;
                    var config = type.GetNestedType("PipelineConfig", BindingFlags.NonPublic)!;
                    object Applied() => config.GetMethod("From")!.Invoke(null, [s])!;
                    Set("_appliedConfig", Applied());
                    type.GetMethod("ConnectEncodedFrames", Fields)!.Invoke(engine, [session, s, (width, height), encoder, true, null]);
                    var deliver = (Action<EncodedFrame>)typeof(VideoEncoder).GetField("FrameEncoded", Fields)!.GetValue(encoder)!;
                    deliver(new EncodedFrame(data, 0, packets[0].Length, start + seconds * Second, Second / 60, true));
                    var retained = Get<List<ReplayEngine.RescuedPart>>("_rescued").Single();
                    if (!retained.AudioTracks.Select(t => t.Kind).SequenceEqual([AudioTrackKind.Game, AudioTrackKind.Mic]))
                        throw new Exception("Delayed IDR took the new audio selection");
                    video.Clear();
                    Console.WriteLine("PASS: delayed restart keyframe kept both tracks of the previous segment");
                    s.TrackMode = previous;
                    Set("_appliedConfig", Applied());
                }
                finally
                {
                    session.DisposeOrdered();
                    Set("_state", EngineState.Running);
                    Set("_pipelineOpen", true);
                }
            }
            start += seconds * Second;
        }
    }

    private static byte[][] ReadAudio(string path)
    {
        byte[] source = File.ReadAllBytes(path);
        var samples = new List<byte[]>();
        for (int pos = 0; pos < source.Length;)
        {
            int size = (source[pos + 3] & 3) << 11 | source[pos + 4] << 3 | source[pos + 5] >> 5;
            if (size <= 7) throw new InvalidDataException("Invalid ADTS frame");
            samples.Add(source[(pos + 7)..(pos + size)]);
            pos += size;
        }
        return samples.Skip(1).ToArray();
    }
}
