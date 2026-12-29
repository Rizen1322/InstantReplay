using System.Diagnostics;
using System.IO;
using Aura.Core.Audio;
using Aura.Core.Saving.Mp4;
using Aura.Core.Tools;

internal static partial class EditorIntegrityCheck
{
    // Test harness only. Use the same graph with libx264 and synthetic fixtures
    // on headless workers without a desktop, GPU or installed hardware encoder.
    private static async Task<string> CpuRender(IReadOnlyList<VideoSegment> segments, string output,
        Func<string[], Task<byte[]>> run, CancellationToken ct)
    {
        var plan = await VideoAssembly.PlanFfmpegAsync(segments, null, .9, ct);
        string script = output + ".txt";
        await File.WriteAllTextAsync(script, plan.Graph, ct);
        try { await run(VideoAssembly.FfmpegArguments(plan, "libx264", script, output, legacy: false)); }
        catch (InvalidDataException ex) when (ex.Message.Contains("Unrecognized option", StringComparison.Ordinal))
        {
            await run(VideoAssembly.FfmpegArguments(plan, "libx264", script, output, legacy: true));
        }
        return output;
    }

    private static async Task TimelineChecks(string root, string tone, string legacy, Func<string[], Task<byte[]>> run,
        CancellationToken ct, bool cpuOnly)
    {
        string FileAt(string name) => Path.Combine(root, name);
        static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
        Task<byte[]> Command(params string[] args) => run(args);
        Task<byte[]> Pixels(string path, string size = "1:1") => Command("-i", path, "-map", "0:v",
            "-vf", $"scale={size},format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "-");
        static Mp4Trim.SourceTrack Video(string input)
        {
            using var file = File.OpenRead(input);
            return Mp4Trim.ReadTracks(Mp4Keyframes.ReadTopLevel(file, "moov")!).Single(t => !t.Audio);
        }

        foreach (var (rate, frames, seconds) in new[] { ("30", 120, 4d), ("60", 240, 4d), ("30000/1001", 120, 4.004) })
        foreach (bool signed in new[] { false, true })
        {
            string id = $"{rate.Replace('/', '-')}-{signed}";
            string input = FileAt($"bframes-{id}.mp4");
            await Command("-f", "lavfi", "-i", $"testsrc2=s=160x96:r={rate}", "-frames:v", frames.ToString(),
                "-c:v", "libx264", "-threads", "2", "-bf", "2", "-g", "60", "-sc_threshold", "0",
                "-movflags", signed ? "+negative_cts_offsets" : "+faststart", input);
            var source = new VideoSegment(input, S(0), S(seconds));
            string output = await VideoAssembly.RenderAsync([source, source, source], FileAt($"joined-{id}.mp4"),
                ct: ct, copyOnly: true);
            var pixels = await Pixels(input, "8:4");
            Require(pixels.Length == frames * 32 && (await Pixels(output, "8:4")).SequenceEqual(
                Enumerable.Repeat(pixels, 3).SelectMany(p => p)), $"Missing or reordered B frames at {id}");
            Require(Video(input).Cts.Any(c => c < 0) == signed, $"Wrong CTS sign at {id}");
        }
        Console.WriteLine("PASS E-05: all B-frames across three clips, 30/60/30000:1001, both CTS modes");

        string delayed = FileAt("delayed.mp4");
        await Command("-f", "lavfi", "-i", "color=c=gray:s=320x180:r=30:d=3,geq=lum=60+N:cb=128:cr=128",
            "-i", tone, "-map", "0:v", "-map", "1:a", "-vf", "setpts=PTS+1/TB", "-fps_mode", "passthrough",
            "-c:v", "libx264", "-threads", "2", "-bf", "0", "-g", "60", "-c:a", "copy", delayed);
        var framesIn = await Pixels(delayed);
        Require(framesIn.Length == 90 && framesIn.All(p => p > 20), "Invalid delayed video fixture");
        var whole = new VideoSegment(delayed, S(0), S(4));
        string auto = await VideoAssembly.RenderAsync([whole], FileAt("delayed-auto.mp4"), ct: ct, copyOnly: cpuOnly);
        Require((await Pixels(auto)).SequenceEqual(framesIn) && Math.Abs(Video(auto).Pts(0) - 1) < .001,
            "The copy lost its video offset");
        foreach (var (start, end, black, nonBlack) in new[] { (0d, 4d, 30, 90), (.5, 2d, 15, 30), (0d, .8, 24, 0) })
        {
            var segment = whole with { Start = S(start), End = S(end) };
            string path = cpuOnly ? await CpuRender([segment], FileAt($"delayed-{black}.mp4"), run, ct) :
                await VideoAssembly.RenderAsync([segment], FileAt($"delayed-{black}.mp4"), ct: ct, forceRender: true);
            var pixels = await Pixels(path);
            Require(pixels.Length == black + nonBlack && pixels.Take(black).All(p => p < 10) &&
                pixels.Skip(black).Zip(framesIn).All(p => Math.Abs(p.First - p.Second) <= 3),
                $"Wrong number of black/content frames: {pixels.TakeWhile(p => p < 10).Count()} / {pixels.Length}");
            var video = Video(path);
            Require(video.Dts.Zip(video.Dts.Skip(1)).All(p => p.First < p.Second), "Duplicate DTS at the gap");
            foreach (var item in start == 0 && end == 4 ? new[] { path, auto } : [path])
            {
                var sound = await Command("-i", item, "-map", "0:a", "-ac", "1", "-ar", "48000", "-f", "s16le", "-");
                Require(Math.Abs(sound.Length / 96000d - (end - start)) < .044 &&
                    Math.Abs(Markers(sound).Single() - (.59 - start)) < .044, $"Delayed video changed its audio in {item}");
            }
        }
        Console.WriteLine("PASS E-06: delayed first frame, strict DTS, audio intact, cuts before/within/across gap");
        var candidates = Ffmpeg.H264Candidates([" V..... mpeg4", " V..... libx264rgb", " V..... h264_amf",
            " V..... h264_qsv", " V..... libx264", " V..... h264_nvenc"]);
        Require(candidates.SequenceEqual(new[] { "h264_nvenc", "h264_qsv", "h264_amf", "libx264" }),
            "Wrong H.264 fallback order");
        Require(Ffmpeg.H264Candidates([" V..... mpeg4", " V..... libx264rgb"]).Length == 0,
            "An unrelated encoder can be selected as H.264");
        var tried = new List<string>();
        string fallback = FileAt("fallback-h264.mp4");
        var chosen = await VideoAssembly.FirstWorkingH264Async(candidates,
            name => Task.FromResult(name != "h264_qsv"), async encoder =>
            {
                tried.Add(encoder);
                if (encoder != "libx264") return false;
                await CpuRender([whole], fallback, run, ct);
                return true;
            }, ct);
        Require(chosen == "libx264" && tried.SequenceEqual(new[] { "h264_nvenc", "h264_amf", "libx264" }),
            "Skipped an available encoder after NVENC failure");
        var fallbackVideo = await Pixels(fallback);
        Require(fallbackVideo.Length == 120 && fallbackVideo.Take(30).All(p => p < 10) &&
            fallbackVideo.Skip(30).All(p => p > 20), $"FFmpeg video offset changed: {fallbackVideo.Length} frames");
        Require(Video(fallback).Stsd.AsSpan(20, 4).SequenceEqual("avc1"u8), "Not H.264");
        Require(await VideoAssembly.FirstWorkingH264Async(["h264_nvenc"], _ => Task.FromResult(true),
            _ => Task.FromResult(false), ct) is null, "Should select Windows when all H.264 encoders fail");
        Console.WriteLine("PASS E-16: failed NVENC, failed QSV probe, failed AMF, libx264 output avc1, Windows fallback");

        foreach (string transform in new[] { "90", "180", "270", "flip" })
        {
            string rotated = FileAt($"rotate-{transform}.mp4");
            string[] options = transform == "flip" ? ["-display_hflip:v:0"] : ["-display_rotation:v:0", transform];
            await run([..options, "-i", FileAt("bframes-30-False.mp4"), "-c", "copy", rotated]);
            string trim = await VideoEditor.TrimLosslessAsync(rotated, S(0), S(4), ct: ct);
            string part = await VideoAssembly.RenderAsync([new VideoSegment(rotated, S(0), S(4))],
                FileAt($"assembly-{transform}.mp4"), ct: ct, copyOnly: true);
            var control = await Pixels(rotated, "16:16");
            foreach (string item in new[] { trim, part })
                Require(Video(rotated).Display!.SequenceEqual(Video(item).Display!) &&
                    (await Pixels(item, "16:16")).SequenceEqual(control), $"Lost transformation {transform}");
        }
        Console.WriteLine("PASS E-07: display matrix and displayed pixels match at 90/180/270 degrees and reflection");

        string gap = FileAt("gap.mp4");
        await Command("-i", tone, "-c:v", "copy", "-af", "asetpts='PTS+if(gte(T,0.3),1/TB,0)'", "-c:a", "aac", gap);
        var wave = AudioWaveform.Read(gap, ct).Single();
        Require(Math.Abs(Array.FindIndex(wave.Peaks, x => x > .35f) / (double)wave.PointsPerSecond - 1.59) <= .02 &&
            wave.Peak(0, 1.5) < .05 && wave.Peak(1.59, 1.65) > .35 && wave.Peak(1.5, 2.5) > .35,
            "The waveform lost the timestamp gap");
        Require(AudioWaveform.Read(legacy, ct).Single().Peaks.All(p => p < .35), "Waveform displayed a deleted marker");
        Console.WriteLine("PASS E-12: waveform follows the timestamp gap at both zoom levels and suppresses hidden audio");
        await CheckWaveWindows(root, run, ct);
    }

    private static async Task CheckWaveWindows(string root, Func<string[], Task<byte[]>> run, CancellationToken ct)
    {
        string five = Path.Combine(root, "five-min.mp4"), longFile = Path.Combine(root, "three-hours.mp4");
        await run(["-f", "lavfi", "-i", "color=s=128x72:r=1:d=300", "-f", "lavfi", "-i",
            "anullsrc=r=48000:cl=stereo:d=300", "-map", "0:v", "-map", "1:a", "-map", "1:a",
            "-c:v", "libx264", "-bf", "0", "-threads", "2", "-c:a", "aac", five]);
        await run(["-stream_loop", "35", "-i", five, "-map", "0", "-c", "copy", longFile]);
        foreach (var (name, minutes) in new[] { (five, 5), (longFile, 180) })
        {
            long baseline = GC.GetTotalMemory(true), peak = baseline;
            void Sample()
            {
                long current = GC.GetTotalMemory(false), seen;
                do { seen = Interlocked.Read(ref peak); if (current <= seen) break; }
                while (Interlocked.CompareExchange(ref peak, current, seen) != seen);
            }
            // Samples include live MP4 tables and temporary managed allocations,
            // but do not describe the process working set or the native decoder.
            await using var monitor = new System.Threading.Timer(_ => Sample(), null, 0, 2);
            using var source = new Mp4AudioSource(name, ct);
            var selected = source.Select(1, ct);
            Sample();
            var end = TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1);
            var from = end - TimeSpan.FromSeconds(3);
            Require(selected.DurationSamples >= selected.SampleAt(end), "Truncated audio fixture");
            var packets = selected.Windows(selected.SampleAt(from), selected.SampleAt(end)).Sum(w => w.Stop - w.First);
            Require(packets is >= 140 and <= 145, $"Unexpected number of indexed AAC packets {packets}");
            string path = name + ".wav";
            AudioMixdown.WriteGapFilledWav(selected, from, end, path, ct);
            Sample();
            await monitor.DisposeAsync();
            long bytes = new FileInfo(path).Length;
            Require(bytes == 44 + 3 * 48000 * 4, "WAV contains data outside the requested window");
            File.Delete(path);
            long live = GC.GetTotalMemory(true) - baseline;
            Require(live < (48L << 20), "AAC payload or unselected tracks retained");
            Require(peak - baseline < (96L << 20), "Unexpected managed peak during a small selection");
            using var stop = new CancellationTokenSource();
            int calls = 0;
            var timer = Stopwatch.StartNew();
            try
            {
                AudioMixdown.ReadPcm(selected, 0, selected.DurationSamples, (_, _) =>
                {
                    if (++calls == 5) { timer.Restart(); stop.Cancel(); }
                }, stop.Token);
                throw new Exception("Ignored cancellation");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            timer.Stop();
            Require(calls <= 6, "Cancellation kept decoding the track");
            try
            {
                AudioMixdown.WriteGapFilledWav(selected, TimeSpan.Zero, TimeSpan.FromHours(7), path, ct);
                throw new Exception("The RIFF size limit was ignored");
            }
            catch (InvalidDataException) { Require(!File.Exists(path), "Oversized WAV was created"); }
            Console.WriteLine($"PASS E-08: {minutes} min, {packets} AAC packets, {bytes} WAV bytes, sampled managed peak +{peak - baseline} bytes, retained {live}, cancellation {timer.Elapsed.TotalMilliseconds:F3} ms");
            GC.KeepAlive(source);
        }
    }
}
