using System.Diagnostics;
using System.IO;
using Aura.Core.Audio;
using Aura.Core.Buffering;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;
using Vortice.MediaFoundation;

/// <summary>Синтетические клипы Windows AAC. Их независимо декодирует tests/ReplaySoak.SelfCheck/ci.py.</summary>
internal static class AudioBoundaryCheck
{
    private const long Second = TimeSpan.TicksPerSecond;
    private const long Origin = 2 * Second;
    private const int Rate = AacEncoder.SampleRate;
    private static long PacketTicks(int count) => count * (long)AacEncoder.FrameSamples * Second / Rate;
    private static readonly int[] Rates = [30, 60, 120, 240];

    public static void Run(string root)
    {
        MediaFactory.MFStartup();
        try
        {
            var source = new VideoSource(root);
            foreach (int delay in new[] { 0, 240, 512, 1019 }) CheckTail(source, delay);
            CheckSwitches(source);
        }
        finally { MediaFactory.MFShutdown(); }
    }

    private sealed class VideoSource
    {
        private readonly byte[] _raw;
        private readonly (int Offset, int Size, bool Key)[] _video;
        private readonly Mp4VideoFormat _format;
        private readonly string _output;

        public VideoSource(string root)
        {
            _output = Directory.CreateDirectory(Path.Combine(root, "edges")).FullName;
            _raw = File.ReadAllBytes(Path.Combine(root, "source.h264"));
            int offset = 0;
            _video = File.ReadAllLines(Path.Combine(root, "source.csv")).Select(line =>
            {
                string[] fields = line.Split(',');
                int size = int.Parse(fields[0]);
                offset += size;
                return (offset - size, size, fields[1].Contains('K'));
            }).ToArray();
            _format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 640, 360, [],
                _raw.AsSpan(0, _video[0].Size));
        }

        public ManualRecorder Create(string name, int fps, int frames, AudioTrackKind kind,
            Action<ManualRecorder, long>? onFrame = null)
        {
            var format = _format with { FrameRate = fps };
            var audio = new Mp4AudioFormat(Rate, 2, Mp4AudioFormat.AacLcConfig(Rate, 2), 192000, kind.ToString());
            var recorder = new ManualRecorder(Path.Combine(_output, name + ".mp4"), _ => format,
                [(kind, audio)], Second / fps);
            for (int i = 0; i < frames; i++)
            {
                var (offset, size, key) = _video[i % _video.Length];
                long pts = i * Second / fps;
                recorder.OnFrame(new EncodedFrame(_raw, offset, size, Origin + pts,
                    (i + 1L) * Second / fps - pts, key));
                onFrame?.Invoke(recorder, Origin + (i + 1L) * Second / fps);
            }
            recorder.SealVideo();
            return recorder;
        }
    }

    private static void CheckTail(VideoSource source, int delay)
    {
        const int block = AudioMixerEngine.BlockFrames;
        long start = Origin - delay * Second / Rate;
        var delivered = new List<(long Pts, byte[] Frame)>();
        using var encoder = new AacEncoder(2, 192000);
        encoder.FrameReady += (frame, pts) => delivered.Add((pts, frame.ToArray()));
        var blocks = new float[block * 2];
        var firstReady = new Dictionary<long, int>();
        long[] ends = Rates.SelectMany(fps => Enumerable.Range(fps * 2 + 1, fps * 6)
            .Select(n => Origin + n * Second / fps)).Distinct().Order().ToArray();
        int next = 0;
        for (int i = 0; i < 850 && next < ends.Length; i++)
        {
            for (int j = 0; j < block; j++)
            {
                int sample = i * block + j - delay;
                int hz = sample < Rate * 2.2 ? 440 : 997;
                blocks[j * 2] = blocks[j * 2 + 1] = (float)(.25 * Math.Sin(Math.Tau * hz * sample / Rate));
            }
            encoder.Encode(blocks, block, start + i * Second / 100);
            if (delivered.Count > 0 && encoder.LastOutputEndTicks != start + PacketTicks(delivered.Count))
                throw new Exception("AAC positions diverged from actual output");
            while (next < ends.Length && encoder.LastOutputEndTicks >= ends[next])
                firstReady.Add(ends[next++], delivered.Count);
        }
        if (delay == 0)
        {
            // No codec-provided silence. Publish the fragment at 2 s before the
            // next audio packet arrives. Its position must also survive flattening.
            int packetIndex = 0;
            using var interrupted = source.Create("audio-gap", 60, 360, AudioTrackKind.Game, (writer, end) =>
            {
                while (packetIndex < delivered.Count && delivered[packetIndex].Pts < end)
                {
                    var packet = delivered[packetIndex++];
                    if (packet.Pts < Origin + Second || packet.Pts >= Origin + 3 * Second)
                        writer.OnAudio(AudioTrackKind.Game, packet.Frame, packet.Pts);
                }
            });
            if (interrupted.Finish().Status != ManualRecorder.PublicationStatus.Complete)
                throw new InvalidDataException("A gap spanning two fragments shortened the soundtrack.");
        }
        foreach (int fps in Rates)
        {
            for (int n = fps * 2 + 1; n <= fps * 8; n++)
            {
                long end = Origin + n * Second / fps;
                int count = firstReady[end];
                if (delivered[count - 1].Pts + PacketTicks(1) + 1 < end)
                    throw new Exception($"AAC shortage at {fps} fps, frame {n}, offset {delay}");
            }
            int frames = 142 * fps / 60;
            using var recorder = source.Create($"tail-{fps}-{delay}", fps, frames, AudioTrackKind.Game);
            int packets = firstReady[recorder.LastVideoEndTicks];
            foreach (var packet in delivered.Take(packets))
                recorder.OnAudio(AudioTrackKind.Game, packet.Frame, packet.Pts);
            var result = recorder.Finish();
            if (result.Status != ManualRecorder.PublicationStatus.Complete) throw new Exception($"Incomplete tail: {result.Error}");
            Console.WriteLine($"PASS: {fps} fps, delay {delay}, {fps * 6} cuts, {packets} AAC packets");
        }
    }

    private static void CheckSwitches(VideoSource source)
    {
        using var recording = source.Create("switch", 60, 240, AudioTrackKind.Mixed);
        using var truncated = source.Create("truncated", 60, 240, AudioTrackKind.Mixed);
        using var mixer = new AudioMixerEngine { MicNeuralDenoise = false };
        int sent = 0, total = 0;
        mixer.FrameEncoded += (kind, frame, _) =>
        {
            if (kind != AudioTrackKind.Mixed || sent >= 47) return;
            long pts = Origin + PacketTicks(total);
            recording.OnAudio(kind, frame, pts);
            if (total < 94) truncated.OnAudio(kind, frame, pts);
            sent++;
            total++;
        };
        foreach (var (game, mic) in new[] { (true, false), (true, true), (false, true), (true, false) })
        {
            sent = 0;
            if (!ReplaySaver.TracksFor(AudioTrackMode.Mixed, game, mic).SequenceEqual([AudioTrackKind.Mixed]))
                throw new Exception("Track identity changed");
            long start = (long)(Stopwatch.GetTimestamp() * ((double)Second / Stopwatch.Frequency)) - 8_000_000;
            mixer.StartMixer(start, game ? Tone(2, 440) : null, mic ? Tone(1, 880) : null, stableMix: true);
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref sent) == 47, 3000))
                throw new Exception("No stereo output during microphone change");
            mixer.FinishInput();

            AudioTimeline Tone(int channels, int hz)
            {
                var line = new AudioTimeline(start, channels);
                var input = new float[Rate * 2 * channels];
                for (int i = 0; i < input.Length; i++)
                    input[i] = (float)(.16 * Math.Sin(Math.Tau * hz * (i / channels) / Rate));
                line.Push(input, Rate * 2, Rate, start, false);
                return line;
            }
        }
        if (recording.Finish().Status != ManualRecorder.PublicationStatus.Complete) throw new Exception("Healthy recording rejected");
        if (truncated.Finish().Status != ManualRecorder.PublicationStatus.Partial)
            throw new Exception("Lost half the audio without a partial result");
        Console.WriteLine("PASS: 4 source configurations in one MP4 and a separate partial-audio control");
    }
}
