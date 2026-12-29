using System.Diagnostics;
using System.IO;
using Aura.Core.Audio;
using Aura.Core.Buffering;

/// <summary>Настоящие микшер, AAC и декодер Windows. Все входы синтетические.</summary>
internal static class MixerCheck
{
    private const int Rate = AudioTimeline.Rate;
    private static long Origin() => (long)(Stopwatch.GetTimestamp() *
        (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)) - 9_000_000;

    private static AudioTimeline Tone(long origin, int channels, int hz)
    {
        var line = new AudioTimeline(origin, channels);
        var data = new float[Rate * 2 * channels];
        for (int i = 0; i < data.Length; i++)
            data[i] = (float)(0.18 * Math.Sin(2 * Math.PI * hz * (i / channels) / Rate));
        line.Push(data, data.Length / channels, Rate, origin, false);
        return line;
    }

    private static double Level(List<float> pcm, int hz)
    {
        double re = 0, im = 0;
        const int count = Rate / 4;
        for (int i = 0; i < count; i++)
        {
            double phase = Math.Tau * hz * i / Rate;
            re += pcm[(count + i) * 2] * Math.Cos(phase);
            im += pcm[(count + i) * 2] * Math.Sin(phase);
        }
        return 2 * Math.Sqrt(re * re + im * im) / count;
    }

    public static void Run()
    {
        CheckAacFailures();
        CheckSubscriberFailures();
        CheckDenoiserSwitch();
        CheckMicrophoneStart();
        CheckLimiterOutput();
        using var mixer = new AudioMixerEngine { MicNeuralDenoise = false };
        var packets = new List<byte[]>();
        int warnings = 0;
        mixer.Warning += _ => Interlocked.Increment(ref warnings);
        mixer.FrameEncoded += (kind, frame, _) =>
        {
            if (kind == AudioTrackKind.Mixed) packets.Add(frame.ToArray());
        };
        foreach (var (game, mic) in new[] { (true, false), (true, true), (true, false), (false, true) })
        {
            packets.Clear();
            long start = Origin();
            mixer.StartMixer(start, game ? Tone(start, 2, 440) : null,
                mic ? Tone(start, 1, 880) : null, stableMix: true);
            var format = mixer.FormatOf(AudioTrackKind.Mixed) ?? throw new Exception("Missing stereo mix");
            if (format.Channels != 2 || !SpinWait.SpinUntil(
                    () => mixer.EncodedThrough([AudioTrackKind.Mixed], start + 5_500_000), 3000))
                throw new Exception("Mixed AAC stopped progressing");
            mixer.FinishInput();
            if (packets.Count < 40 || mixer.IsRunning || warnings != 0)
                throw new Exception($"Missing delayed audio or unexpected failure ({packets.Count} packets)");
            var pcm = new List<float>();
            using var decoder = new AacDecoder(Rate, 2, format.AudioSpecificConfig);
            for (int i = 0; i < packets.Count; i++)
                decoder.Decode(packets[i], i * ReplayAudioBuffer.FrameTicks, pcm);
            decoder.Complete(pcm);
            double left = Level(pcm, 440), right = Level(pcm, 880);
            if ((game ? left < 0.1 : left > 0.01) || (mic ? right < 0.1 : right > 0.01))
                throw new Exception($"Incorrect mix game={game} mic={mic}, 440 Hz={left}, 880 Hz={right}");
            Console.WriteLine($"PASS: game={game} mic={mic}, packets={packets.Count}, 440 Hz={left:F4}, 880 Hz={right:F4}");
        }
        // Стереовход в моноячейке вызывает ошибку чтения на самом потоке микшера.
        long fault = Origin();
        mixer.StartMixer(fault, null, Tone(fault, 2, 880), stableMix: true);
        if (!SpinWait.SpinUntil(() => !mixer.IsRunning && Volatile.Read(ref warnings) == 1, 3000))
            throw new Exception("Failed mixer still running or warning not delivered exactly once");
        mixer.Stop();
        Console.WriteLine("PASS: failed mixer stopped, single warning");
        CheckLateRelease();
    }

    private static void CheckMicrophoneStart()
    {
        foreach (var (ptt, opened, gain, filter) in new[]
        {
            (true, false, 1f, false), (true, false, 1f, true),
            (false, false, 0f, false), (false, false, 0f, true), (true, true, 1f, false)
        })
        {
            using var mixer = new AudioMixerEngine
            {
                MicNeuralDenoise = filter, MicVolume = gain, PushToTalkEnabled = ptt
            };
            long start = Origin();
            if (opened) mixer.PushToTalk.Set(true, start);
            var mic = new List<byte[]>();
            var mix = new List<byte[]>();
            mixer.FrameEncoded += (kind, frame, _) =>
            {
                if (kind == AudioTrackKind.Mic) mic.Add(frame.ToArray());
                if (kind == AudioTrackKind.Mixed) mix.Add(frame.ToArray());
            };
            mixer.StartMixer(start, null, Tone(start, 1, 880), stableMix: true);
            var mono = mixer.FormatOf(AudioTrackKind.Mic)!;
            var stereo = mixer.FormatOf(AudioTrackKind.Mixed)!;
            if (!SpinWait.SpinUntil(() => mixer.EncodedThrough(
                    [AudioTrackKind.Mic, AudioTrackKind.Mixed], start + 3_000_000), 3000))
                throw new TimeoutException("No microphone packets");
            mixer.FinishInput();
            foreach (var (data, format) in new[] { (mic, mono), (mix, stereo) })
            {
                var pcm = Decode(data, format.Channels, format.AudioSpecificConfig);
                if (pcm.Count < Rate / 4 * format.Channels) throw new InvalidDataException("Short microphone test");
                float peak = pcm.Take(Rate / 20 * format.Channels).Max(Math.Abs);
                if (opened ? peak < .05f : pcm.Max(Math.Abs) > 1e-5f)
                    throw new Exception($"Incorrect microphone gate at startup: {peak}");
                Console.WriteLine($"PASS: AAC {format.Channels}ch, PTT={ptt}/{opened}, volume={gain}, RNNoise={filter}, first 50ms peak={peak:F6}");
            }
        }
    }

    private static List<float> Decode(List<byte[]> packets, int channels, byte[] config)
    {
        var pcm = new List<float>();
        using var decoder = new AacDecoder(Rate, channels, config);
        for (int i = 0; i < packets.Count; i++)
            decoder.Decode(packets[i], i * 1024L * TimeSpan.TicksPerSecond / Rate, pcm);
        decoder.Complete(pcm);
        return pcm;
    }

    private static void CheckLimiterOutput()
    {
        const int frames = 480;
        var limiter = new Limiter(2);
        using var encoder = new AacEncoder(2, AudioMixerEngine.GameBitrate);
        var packets = new List<byte[]>();
        encoder.FrameReady += (frame, _) => packets.Add(frame.ToArray());
        var block = new float[frames * 2];
        float peak = 0;
        for (int batch = 0; batch < 200; batch++)
        {
            for (int i = 0; i < frames; i++)
            {
                int t = batch * frames + i;
                double phase = Math.Tau * t / Rate;
                float mix = batch < 100
                    ? (i == 120 ? 1 + batch % 10 : 0)
                    : (float)(2 * (Math.Sin(440 * phase) + Math.Sin(880 * phase) + Math.Sin(2017 * phase)));
                block[i * 2] = mix;
                block[i * 2 + 1] = -mix * .5f;
            }
            limiter.Process(block, frames);
            peak = Math.Max(peak, block.Max(Math.Abs));
            encoder.Encode(block, frames, batch * 100_000L);
        }
        encoder.Complete();
        var pcm = Decode(packets, 2, encoder.AudioSpecificConfig);
        float decoded = pcm.Max(Math.Abs);
        if (peak is < .89f or > .891f || !float.IsFinite(decoded) || decoded < .2f || pcm.Count < 3 * Rate)
            throw new Exception($"Incorrect limiter result: {peak}, {decoded}, {pcm.Count}");
        Console.WriteLine($"PASS: limiter 1-10x impulses and three simultaneous tones, PCM peak={peak:F6}, decoded AAC peak={decoded:F6}");
    }

    private static void CheckAacFailures()
    {
        const long time = 123456789;
        const int error = unchecked((int)0x80004005);
        int more = Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput.Code;
        int change = Vortice.MediaFoundation.ResultCode.TransformStreamChange.Code;
        if (AacTransform.CheckOutput(0, time) != AacOutput.Packet ||
            AacTransform.CheckOutput(more, time) != AacOutput.NeedInput ||
            AacTransform.CheckOutput(more, time, 8) != AacOutput.NeedInput ||
            AacTransform.CheckOutput(change, time, 7) != AacOutput.Renegotiate)
            throw new Exception("Invalid AAC transition");
        foreach (var (hr, count) in new (int, int?)[] { (error, null), (error, 0), (change, 8), (change, null) })
        {
            try
            {
                AacTransform.CheckOutput(hr, time, count);
                throw new Exception("Failed AAC output appeared healthy");
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == hr &&
                ex.Message.Contains(time.ToString()) && ex.Message.Contains($"0x{hr:X8}")) { }
        }
        Console.WriteLine("PASS: AAC wait, output, renegotiation limit, error HRESULT and timestamp");
    }

    private static void CheckSubscriberFailures()
    {
        using var mixer = new AudioMixerEngine();
        int warnings = 0, delivered = 0;
        mixer.Warning += _ => Interlocked.Increment(ref warnings);
        mixer.FrameEncoded += (_, _, _) => throw new IOException("Synthetic broken consumer");
        mixer.FrameEncoded += (_, _, _) => Interlocked.Increment(ref delivered);
        for (int generation = 1; generation <= 2; generation++)
        {
            long start = Origin();
            int before = delivered;
            mixer.StartMixer(start, Tone(start, 2, 440), null, false);
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref delivered) > before + 20 &&
                    Volatile.Read(ref warnings) == generation, 3000))
                throw new Exception("One consumer suppressed the second or no warning was delivered");
            mixer.Stop();
        }
        Console.WriteLine("PASS: independent consumers, one audio warning per failed session");
    }

    private static void CheckDenoiserSwitch()
    {
        const int block = RnnoiseDenoiser.FrameSize;
        var source = new float[2 * Rate];
        for (int i = 0; i < 20 * block; i++)
            source[i] = (float)(0.44 * Math.Sin(Math.Tau * 440 * i / Rate));
        var line = new AudioTimeline(0, 1);
        line.Push(source, source.Length, Rate, 0, false);
        using var filter = new MicrophoneFilter();
        using var reference = RnnoiseDenoiser.TryCreate() ?? throw new Exception("Missing RNNoise library");
        var current = new float[block];
        var referenceBlock = new float[block];
        line.Read(0, referenceBlock, block);
        reference.ProcessBlock(referenceBlock);
        float max = 0;
        for (int i = 0; i < 175; i++)
        {
            filter.Read(line, i * block, current, i < 20 || i >= 120 && i % 4 < 2);
            if (i < 20)
            {
                line.Read((i + 1) * block, referenceBlock, block);
                reference.ProcessBlock(referenceBlock);
                if (i > 0 && !current.SequenceEqual(referenceBlock))
                    throw new Exception("Wet and dry blocks do not refer to the same 10 ms");
            }
            if (i >= 120) max = Math.Max(max, current.Max(Math.Abs));
        }
        if (max > 0.00001f) throw new Exception($"Stale microphone energy after re-enable: {max}");
        Console.WriteLine($"PASS: RNNoise aligned by 480 samples, peak after 1s disabled and repeated toggles: {max:F6}");
    }

    private static void CheckLateRelease()
    {
        using var mixer = new AudioMixerEngine { MicNeuralDenoise = false };
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Thread? old = null;
        int stale = 0;
        mixer.FrameEncoded += (kind, _, _) =>
        {
            if (kind == AudioTrackKind.Game && old is null)
            {
                old = Thread.CurrentThread;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            else if (old == Thread.CurrentThread) Interlocked.Increment(ref stale);
        };
        try
        {
            long first = Origin();
            mixer.StartMixer(first, Tone(first, 2, 440), null, stableMix: true);
            if (!entered.Wait(3000)) throw new TimeoutException("Mixer did not enter the callback");
            mixer.Stop();
            long next = Origin();
            mixer.StartMixer(next, Tone(next, 2, 220), null, stableMix: true);
            release.Set();
            if (old is null || !old.Join(3000) || stale != 0 || !mixer.IsRunning ||
                !SpinWait.SpinUntil(() => mixer.EncodedThrough([AudioTrackKind.Mixed], next + 4_000_000), 3000))
                throw new Exception("Retired mixer published stale packets or interrupted the new generation");
            Console.WriteLine("PASS: delayed mixer release leaves next generation and AAC output intact");
        }
        finally { release.Set(); }
    }
}
