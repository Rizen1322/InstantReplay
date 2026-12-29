using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Aura.Core.Saving.Mp4;
using Aura.Core.Tools;

/// <summary>
/// Headless regression checks. Requires FFmpeg with lavfi, libx264 and AAC.
/// dotnet run --project tests/VideoAssembly.SelfCheck -c Release -p:Platform=x64 -- --editor-integrity
/// </summary>
internal static partial class EditorIntegrityCheck
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    // Only the synthetic test host can run the explicitly supplied test encoder.
    // Product FFmpeg paths still go through ExecutableTrust.
    internal static async Task RenderLibx264Async(VideoSegment[] parts, string output, string executable)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await CpuRender(parts, output, args => RunFfmpegAsync(Path.GetFullPath(executable), args, limit.Token), limit.Token);
    }

    private static async Task<byte[]> RunFfmpegAsync(string ffmpeg, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-v", "error", "-nostdin", "-n" }.Concat(args)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var data = new MemoryStream();
        var output = process.StandardOutput.BaseStream.CopyToAsync(data);
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(ct); }
        catch
        {
            await Ffmpeg.StopAsync(process, Task.WhenAll(output, error));
            throw;
        }
        await output;
        Require(process.ExitCode == 0, await error);
        return data.ToArray();
    }

    public static async Task Run(string root, string? ffmpeg, bool cpuOnly = false)
    {
        // The small FFmpeg packaged beside Aura lacks the synthetic input filters.
        ffmpeg ??= (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(p => Path.Combine(p, "ffmpeg.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Pass the full path to FFmpeg after --editor-integrity.");
        ffmpeg = Path.GetFullPath(ffmpeg);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        CancellationToken ct = limit.Token;
        string FileAt(string name) => Path.Combine(root, name);
        static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

        Task<byte[]> Command(params string[] args) => RunFfmpegAsync(ffmpeg, args, ct);

        Task<byte[]> Picture(string path, bool raw = false) => Command("-ignore_editlist", raw ? "1" : "0",
            "-i", path, "-map", "0:v", "-vf", "scale=1:1,format=gray", "-fps_mode", "passthrough", "-f", "rawvideo", "-");
        Task<byte[]> Sound(string path, bool raw = false) => Command("-ignore_editlist", raw ? "1" : "0",
            "-i", path, "-map", "0:a:0", "-ac", "1", "-ar", "48000", "-f", "s16le", "-");

        async Task NoMarkers(string path, int expected)
        {
            foreach (bool raw in new[] { false, true })
            {
                var pictures = await Picture(path, raw);
                var sound = await Sound(path, raw);
                Require(Math.Abs(pictures.Length - expected) <= 1 && pictures.All(p => p < 175),
                    $"{path} ignore_editlist={raw}: {pictures.Length} frames, {pictures.Count(p => p >= 175)} white");
                Require(sound.Length > 0 && Markers(sound).Length == 0, $"{path} ignore_editlist={raw}: audible marker");
            }
        }

        string tone = FileAt("tone.mp4");
        await Command("-f", "lavfi", "-i", "color=c=black:s=320x180:r=30:d=4",
            "-f", "lavfi", "-i", @"aevalsrc=if(between(t\,0.59\,0.91)\,0.8*sin(2*PI*660*t)\,0):s=48000:d=4",
            "-vf", "drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='between(t,0.59,0.91)'",
            "-c:v", "libx264", "-threads", "2", "-bf", "0", "-g", "60", "-sc_threshold", "0",
            "-c:a", "aac", "-ac", "2", "-movie_timescale", "1000", tone);
        Require((await Picture(tone)).Count(p => p >= 175) == 10 && Markers(await Sound(tone)).Length == 1,
            "The synthetic control must include both markers");

        foreach (bool empty in new[] { false, true })
        {
            string input = FileAt(empty ? "fragmented.mp4" : "hybrid.mp4");
            await Command("-i", tone, "-c", "copy", "-movflags",
                "+frag_keyframe+default_base_moof" + (empty ? "+empty_moov" : ""), input);
            var before = File.ReadAllBytes(input);
            string output = input + ".vegas.mp4", part = input + ".part";
            Require(Mp4Defragment.ConvertCopy(input, output), "Failed to make Vegas copy");
            Require(before.SequenceEqual(File.ReadAllBytes(input)), "Vegas conversion changed the source");
            File.Copy(input, part);
            string recovered = Mp4Defragment.RecoverPart(part) ?? throw new Exception("Recovery failed");
            var pictures = await Picture(input);
            var pcm = await Sound(input);
            Require(pictures.Length == 120 && pcm.Length > 0, "Invalid source");
            foreach (var copy in new[] { output, recovered })
            {
                var convertedPictures = await Picture(copy);
                var convertedSound = await Sound(copy);
                Require(pictures.SequenceEqual(convertedPictures) && pcm.SequenceEqual(convertedSound),
                    $"Decoded data changed in {copy}");
            }
        }
        Console.WriteLine("PASS E-01: decoded video and PCM match in both recovered and Vegas copies");

        Task<string> Render(IReadOnlyList<VideoSegment> parts, string name) => cpuOnly
            ? CpuRender(parts, FileAt(name), Command, ct)
            : VideoAssembly.RenderAsync(parts, FileAt(name), ct: ct);
        Task<string> Trim(string path, TimeSpan from, TimeSpan to) => cpuOnly
            ? CpuRender([new(path, from, to)], FileAt($"cpu-{Guid.NewGuid():N}.mp4"), Command, ct)
            : VideoEditor.TrimAutoAsync(path, from, to, ct: ct);
        var source = new VideoSegment(tone, S(0), S(4));
        var pieces = VideoSegment.Remove([source], S(.5), S(1.2));
        await NoMarkers(await Render(pieces, "removed.mp4"), 99);
        await NoMarkers(await Trim(tone, S(1.3), S(1.95)), 20);
        string hidden = await VideoEditor.TrimLosslessAsync(tone, S(1.3), S(1.95), ct: ct);
        Require((await Picture(hidden, true)).Any(p => p >= 175), "Lossless control must contain hidden samples");
        await NoMarkers(await Trim(hidden, S(0), S(.65)), 20);
        var twoCuts = VideoSegment.Remove(pieces, S(0), S(.2));
        string edited = await Render(twoCuts, "twice.mp4");
        await NoMarkers(edited, 93);
        if (!cpuOnly)
        {
            string fallback = FileAt("vlc.mp4");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await VideoAssembly.RenderWithVlcAsync(twoCuts, fallback, null, new CancelOnProgress(cancel), cancel.Token)
                    .WaitAsync(TimeSpan.FromSeconds(30));
                throw new Exception("VLC ignored cancellation from progress");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !ct.IsCancellationRequested) { }
            Require(!File.Exists(fallback) && !Directory.GetDirectories(root, ".aura-normalize-*").Any(),
                "VLC left a file after cancellation from progress");
            await VideoAssembly.RenderWithVlcAsync(twoCuts, fallback, null, null, ct);
            await NoMarkers(fallback, 93);
            Console.WriteLine("PASS Q-09: cancelled VLC on progress, no partial files and successful retry");
        }
        Console.WriteLine("PASS E-02: no deleted markers with or without edit lists");

        string legacy = FileAt("legacy.mp4");
        MakeLegacyEditList(tone, legacy);
        Require((await Picture(legacy, true)).Any(p => p >= 175) && Markers(await Sound(legacy, true)).Length == 1,
            "Legacy fixture has no hidden content");
        Require((await Picture(legacy)).Length == 93 && Markers(await Sound(legacy)).Length == 0,
            "Legacy fixture has an invalid presentation timeline");
        string explicitCopy = await VideoAssembly.RenderAsync(twoCuts, FileAt("copied.mp4"), ct: ct, copyOnly: true);
        foreach (var input in new[] { edited, legacy, explicitCopy })
        {
            TimeSpan end = (await VideoAssembly.ReadInfoAsync(input, ct)).Duration;
            if (!cpuOnly) await NoMarkers(await VideoEditor.TrimPreciseAsync(input, S(0), end, ct: ct), 93);
            await NoMarkers(await Trim(input, S(0), end), 93);
        }
        Console.WriteLine("PASS E-03: second generation stays clean, including old multi-edit MP4");

        foreach (bool variable in new[] { false, true })
        {
            var segments = Enumerable.Range(0, variable ? 60 : 30)
                .Select(i => source with { End = S(variable ? 1 + (i % 5) * .1 : 4) }).ToArray();
            string output = await VideoAssembly.RenderAsync(segments, FileAt(variable ? "variable.mp4" : "repeat.mp4"),
                ct: ct, copyOnly: variable || cpuOnly);
            var pcm = await Sound(output);
            var markers = Markers(pcm);
            Require(markers.Length == segments.Length, "Wrong number of audio markers");
            double elapsed = 0, maxError = 0;
            for (int i = 0; i < segments.Length; i++)
            {
                maxError = Math.Max(maxError, Math.Abs(markers[i] - (elapsed + .59)));
                elapsed += segments[i].Duration.TotalSeconds;
            }
            Require(maxError < 1024d / 48000 && Math.Abs(pcm.Length / 2 - elapsed * 48000) < 1024,
                $"AAC alignment error {maxError:F6}s in {segments.Length} clips");
            Console.WriteLine($"PASS E-04: {segments.Length} markers, maximum error {maxError:F6}s");
        }

        string multi = FileAt("two-tracks.mp4");
        await Command("-i", tone, "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo:d=5",
            "-itsoffset", "1", "-i", tone, "-map", "0:v", "-map", "1:a", "-map", "2:a",
            "-c:v", "copy", "-c:a:0", "aac", "-c:a:1", "copy", multi);
        await CheckTrackReplacement(root, multi, tone, ct, Command, cpuOnly);
        var filter = typeof(Ffmpeg).GetMethod("MixFilter", BindingFlags.Static | BindingFlags.NonPublic)!;
        var graph = (string)filter.Invoke(null, ["[0:a:0][0:a:1]", 2])!;
        var mixed = await Command("-i", multi, "-filter_complex", graph, "-map", "[aout]", "-ac", "1",
            "-ar", "48000", "-f", "s16le", "-");
        Require(Math.Abs(Markers(mixed).Single() - 1.59) < .022, "Lost the second track delay");
        try
        {
            await Ffmpeg.TrimLosslessAsync(ffmpeg, multi, S(1.85), S(1.95), audioTrackCount: 2, ct: ct);
            throw new Exception("Unsafe stream copy was published");
        }
        catch (NotSupportedException) { }
        string shortClip = await Trim(multi, S(1.85), S(1.95));
        foreach (bool raw in new[] { false, true })
        {
            var video = await Picture(shortClip, raw);
            Require(video.Length is 3 or 4 && video.All(p => p < 175), "A frame from the previous GOP was retained");
            // The delayed marker is audible from 1.59 to 1.91 s in the source.
            // Only its last 60 ms belong to this selection.
            int priming = raw ? (int)Math.Round(48000 * Mp4Trim.ReadTrackTimings(shortClip).Single(t => t.Audio).MediaStartSeconds) : 0;
            CheckSelectedTail(await Sound(shortClip, raw), priming);
        }
        await NoMarkers(await Trim(multi, S(2.25), S(2.35)), 3);
        // Native mixing can read the 48 kHz clip. The two-track mix also has
        // 44.1 kHz and reaches the FFmpeg fallback. Neither may replace a file.
        string occupied = FileAt("occupied.m4a");
        await File.WriteAllTextAsync(occupied, "keep", ct);
        foreach (var (path, count) in new[] { (tone, 1), (multi, 2) })
        {
            try
            {
                await VideoEditor.PrepareMixedAudioAsync(path, occupied, count, ffmpeg, ct);
                throw new Exception("Replaced an existing audio preview");
            }
            catch (IOException) { }
            Require(await File.ReadAllTextAsync(occupied, ct) == "keep", "Damaged a previous audio preview");
        }
        Require(!Directory.EnumerateFiles(root, ".aura-*").Any(), "Leftover temporary files");
        Console.WriteLine("PASS E-11: delayed second track, 100 ms selection and rejected unsafe FFmpeg copy");
        Console.WriteLine("PASS Q-09: native and fallback preview mixing preserve an occupied destination");
        await TimelineChecks(root, tone, legacy, Command, ct, cpuOnly);
        await CheckLibrary(root, tone, ct);
        await CheckPreviews(root, Command);
        if (!cpuOnly) CheckUndo(tone);
    }

    private static async Task CheckTrackReplacement(string root, string multi, string single, CancellationToken ct,
        Func<string[], Task<byte[]>> run, bool cpuOnly)
    {
        string source = Path.Combine(root, "replaced-source.mp4");
        File.Copy(multi, source);
        var old = await VideoAssembly.ReadInfoAsync(source, ct);
        Require(old.AudioTracks == 2, "Two-track fixture did not open");
        File.Copy(single, source, overwrite: true);
        var current = await VideoAssembly.ReadInfoAsync(source, ct);
        Require(current.AudioTracks == 1, "Stale file metadata after source replacement");
        int selection = old.AudioTracks - 1;
        string target = VideoEditor.CreateOutputPath(source);
        foreach (var export in new Func<Task<string>>[]
        {
            () => VideoEditor.TrimLosslessAsync(source, TimeSpan.Zero, current.Duration, selection, ct: ct),
            () => VideoEditor.TrimAutoAsync(source, TimeSpan.Zero, current.Duration, selection, ct: ct),
            () => VideoEditor.TrimPreciseAsync(source, TimeSpan.Zero, current.Duration, selection, ct: ct)
        })
        {
            try { await export(); throw new Exception("Stale selection silently substituted the first track"); }
            catch (InvalidDataException) { }
            Require(!File.Exists(target), "Published output after rejecting a missing track");
        }
        try { VideoEditor.WindowsAudioTrackIndex(source, 1, selection); throw new Exception("Windows clamped the track"); }
        catch (InvalidDataException) { }
        string silent = await VideoEditor.TrimLosslessAsync(source, TimeSpan.Zero, current.Duration, -2, ct: ct);
        Require(Mp4Trim.ReadAudio(silent).Count == 0, "Explicit silent mode retained sound");
        var silentPart = new VideoSegment(source, TimeSpan.Zero, current.Duration)
            { AudioDetached = true, AudioLinked = false };
        string rendered = await CpuRender([silentPart], Path.Combine(root, "silent-x264.mp4"), run, ct);
        Require(Mp4Trim.ReadAudio(rendered).Count == 0, "FFmpeg exported an internal clock as AAC");
        if (!cpuOnly)
        {
            string auto = await VideoEditor.TrimAutoAsync(source, TimeSpan.Zero, current.Duration, -2, ct: ct);
            Require(Mp4Trim.ReadAudio(auto).Count == 0, "Auto mode retained a track on a full silent copy");
            string precise = await VideoEditor.TrimPreciseAsync(source, TimeSpan.Zero, current.Duration, -2, ct: ct);
            Require(Mp4Trim.ReadAudio(precise).Count == 0, "Windows retained an empty AAC track in silent mode");
        }
        Console.WriteLine("PASS E-17: replacement of two tracks by one rejected in three export modes, silent mode preserved");
    }

    private static void CheckSelectedTail(byte[] pcm, int priming)
    {
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        // The FFmpeg AAC encoder emits a silent priming packet which is only
        // exposed when ignoring edit lists. No deleted tone may be present there.
        Require(priming is >= 0 and <= 1024 && !samples[..priming].ContainsAnyExceptInRange((short)-11468, (short)11468),
            "The raw AAC leading samples contain a marker");
        samples = samples[priming..];
        Require(Math.Abs(samples.Length - 4800) <= 1024 && Markers(pcm).Single() <= priming / 48000d + .022,
            "The 100 ms selection lost the start of the delayed track");
        int last = samples.Length - 1;
        while (last >= 0 && Math.Abs((int)samples[last]) <= 11468) last--;
        Require(Math.Abs(last - 2880) <= 1024, "Expected 60 ms of the delayed marker");
    }

    private static double[] Markers(byte[] pcm)
    {
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        var starts = new List<double>();
        int last = -48000;
        for (int i = 0; i < samples.Length; i++)
            if (Math.Abs((int)samples[i]) > 11468)
            {
                if (i - last > 1600) starts.Add(i / 48000d);
                last = i;
            }
        return starts.ToArray();
    }

    // The test input has a final 32-bit moov with a single v0 edit per track.
    // Keep 0.2–0.5 and 1.2–4s without removing any underlying samples.
    private static void MakeLegacyEditList(string source, string destination)
    {
        byte[] data = File.ReadAllBytes(source);
        int Box(string type, int from = 0)
        {
            int pos = data.AsSpan(from).IndexOf(System.Text.Encoding.ASCII.GetBytes(type));
            Require(pos >= 4, "Missing " + type);
            return from + pos - 4;
        }
        int Read(int pos) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
        void Set(int pos, int value) => BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(pos), value);
        int moov = Box("moov"), first = Box("trak", moov), mvhd = Box("mvhd", moov);
        Require(moov + Read(moov) == data.Length && Read(mvhd + 20) == 1000, "Unexpected test MP4");
        Set(mvhd + 24, 3100);
        foreach (int trak in new[] { Box("trak", first + 8), first })
        {
            int edts = Box("edts", trak), elst = Box("elst", trak);
            Require(Read(elst) == 28 && Read(elst + 12) == 1 && data[elst + 8] == 0, "Unexpected edit list");
            int scale = Read(Box("mdhd", trak) + 20), start = Read(elst + 20);
            Set(Box("tkhd", trak) + 28, 3100);
            foreach (int pos in new[] { moov, trak, edts, elst }) Set(pos, Read(pos) + 12);
            Set(elst + 12, 2);
            Set(elst + 16, 300);
            Set(elst + 20, start + scale / 5);
            int second = elst + 28;
            data = [..data[..second], ..new byte[12], ..data[second..]];
            Set(second, 2800);
            Set(second + 4, start + 6 * scale / 5);
            Set(second + 8, 65536);
        }
        File.WriteAllBytes(destination, data);
    }
}
