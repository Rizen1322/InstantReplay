using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Aura.Core.Audio;
using Aura.Core.Library;
using Aura.Core.Saving.Mp4;
using Aura.Core.Tools;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

internal static class SyncCheck
{
    private sealed record TimingInfo(bool Audio, double EmptySeconds, double MediaStartSeconds, double MediaDurationSeconds, bool HasGaps);

    private static IReadOnlyList<TimingInfo> ReadTimings(string path)
    {
        var raw = (System.Collections.IEnumerable)typeof(Mp4Trim)
            .GetMethod("ReadTrackTimings", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [path])!;
        var list = new List<TimingInfo>();
        foreach (object item in raw)
        {
            var t = item.GetType();
            list.Add(new TimingInfo(
                (bool)t.GetProperty("Audio")!.GetValue(item)!,
                (double)t.GetProperty("EmptySeconds")!.GetValue(item)!,
                (double)t.GetProperty("MediaStartSeconds")!.GetValue(item)!,
                (double)t.GetProperty("MediaDurationSeconds")!.GetValue(item)!,
                (bool)t.GetProperty("HasGaps")!.GetValue(item)!));
        }
        return list;
    }

    public static async Task Run(string? ffmpeg, string root, bool useLibx264 = false)
    {
        Directory.CreateDirectory(root);
        Console.WriteLine("SyncCheck: creating fixtures in " + root);

        // 1) Фикстура с пустым отрезком elst для звука (+1.5 с):
        // видео 4 с (чёрное) + 2.5 с тона 440 Гц, смещённого на +1.5 с в elst.
        string? fixtureEncoder = useLibx264 ? null : ffmpeg;
        string elstClip = await CreateAudioElstClipAsync(root, fixtureEncoder);
        var elstTimings = ReadTimings(elstClip);
        Require(elstTimings.Count == 2 && Math.Abs(elstTimings[1].EmptySeconds - 1.5) < 0.05,
            $"Audio elst fixture timing wrong: count={elstTimings.Count}");

        string[] renderers = ffmpeg is not null ? [useLibx264 ? "libx264" : "ffmpeg", "windows", "fallback"] : ["windows", "fallback"];
        foreach (string renderer in renderers)
        {
            string outFull = Path.Combine(root, $"elst-full-{renderer}.mp4");
            await RenderBy(renderer, [new VideoSegment(elstClip, TimeSpan.Zero, TimeSpan.FromSeconds(4))], outFull, ffmpeg);
            var pcmFull = DecodeAudioPcm(outFull, out int rate);
            double early = Amplitude(pcmFull, 2, rate, 440, 0.5);
            double active = Amplitude(pcmFull, 2, rate, 440, 2.5);
            Require(early < 0.01 && active > 0.04,
                $"{renderer} elst full: audio shifted! amp@0.5s={early:F3}, amp@2.5s={active:F3}");

            // Обрезанный клип [0.5s .. 4.0s] -> длина 3.5 с, тон должен начаться на t = 1.0 с
            string outTrim = Path.Combine(root, $"elst-trim-{renderer}.mp4");
            await RenderBy(renderer, [new VideoSegment(elstClip, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(4.0))], outTrim, ffmpeg);
            var pcmTrim = DecodeAudioPcm(outTrim, out int trimRate);
            double trimEarly = Amplitude(pcmTrim, 2, trimRate, 440, 0.3);
            double trimActive = Amplitude(pcmTrim, 2, trimRate, 440, 2.0);
            Require(trimEarly < 0.01 && trimActive > 0.04,
                $"{renderer} elst trim [0.5..4]: audio shifted! amp@0.3s={trimEarly:F3}, amp@2.0s={trimActive:F3}");
        }
        Console.WriteLine($"PASS: audio elst empty edit sync preserved (full and trimmed) in {string.Join(", ", renderers)}");

        // 2) Фикстура с внутренним разрывом звука (stts-разрыв 1.0 с между t=1.0 и t=2.0):
        // тон 880 Гц лежит только ПОСЛЕ разрыва (t=2.0..4.0), до разрыва (0..1.0) — тишина.
        string gapClip = await CreateAudioGapClipAsync(root, fixtureEncoder);
        var gapTimings = ReadTimings(gapClip);
        Require(gapTimings.Count == 2 && gapTimings[1].HasGaps, "Audio gap fixture did not record HasGaps=true");

        foreach (string renderer in renderers.Where(r => r != "fallback"))
        {
            string outGap = Path.Combine(root, $"gap-{renderer}.mp4");
            await RenderBy(renderer, [new VideoSegment(gapClip, TimeSpan.Zero, TimeSpan.FromSeconds(4))], outGap, ffmpeg);
            var pcmGap = DecodeAudioPcm(outGap, out int gapRate);
            double inGap = Amplitude(pcmGap, 2, gapRate, 880, 1.35);
            double afterGap = Amplitude(pcmGap, 2, gapRate, 880, 2.6);
            Require(inGap < 0.01 && afterGap > 0.04,
                $"{renderer} audio gap: sound collapsed across gap! amp@1.35s={inGap:F3}, amp@2.6s={afterGap:F3}");
        }
        Console.WriteLine("PASS: internal audio PTS gap stays synchronized in " + (ffmpeg is null ? "Windows" : "FFmpeg and Windows"));

        // 3) Фикстура VFR MP4: 0..2.0 с чёрное при 30 fps (60 кадров с шагом 1/30),
        //    2.0..4.0 с белое при 60 fps (120 кадров с шагом 1/60), звук 440 Гц на 2.0..4.0 с.
        string vfrClip = await CreateVfrClipAsync(root, fixtureEncoder);
        foreach (string renderer in renderers)
        {
            string outVfr = Path.Combine(root, $"vfr-{renderer}.mp4");
            await RenderBy(renderer, [new VideoSegment(vfrClip, TimeSpan.Zero, TimeSpan.FromSeconds(4))], outVfr, ffmpeg);
            byte lumBefore = await SampleLumaAsync(outVfr, 1.4);
            byte lumAfter = await SampleLumaAsync(outVfr, 2.6);
            var pcmVfr = DecodeAudioPcm(outVfr, out int vfrRate);
            double ampBefore = Amplitude(pcmVfr, 2, vfrRate, 440, 1.4);
            double ampAfter = Amplitude(pcmVfr, 2, vfrRate, 440, 2.6);
            Require(lumBefore < 45 && lumAfter > 180,
                $"{renderer} VFR video transition drifted! lum@1.4s={lumBefore}, lum@2.6s={lumAfter}");
            Require(ampBefore < 0.01 && ampAfter > 0.04,
                $"{renderer} VFR audio drifted! amp@1.4s={ampBefore:F3}, amp@2.6s={ampAfter:F3}");
        }
        Console.WriteLine($"PASS: VFR video+audio alignment preserved in {string.Join(", ", renderers)}");

        // 4) Проверка лимита размера через VLC fallback (bitrateScale)
        string outLimited = Path.Combine(root, "elst-limited-fallback.mp4");
        await VideoAssembly.RenderWithVlcAsync([new VideoSegment(elstClip, TimeSpan.Zero, TimeSpan.FromSeconds(4))],
            outLimited, 1, null, CancellationToken.None, 0.75);
        Require(new FileInfo(outLimited).Length <= 1024L * 1024L, "VLC fallback size limit exceeded 1 MB");
        var pcmLim = DecodeAudioPcm(outLimited, out int limRate);
        Require(Amplitude(pcmLim, 2, limRate, 440, 0.5) < 0.01 && Amplitude(pcmLim, 2, limRate, 440, 2.5) > 0.04,
            "VLC fallback size-limited render lost elst audio sync");
        Console.WriteLine("PASS: VLC fallback size-limit compression preserves size cap and audio sync");
        await CompressionCheck.CheckVlcAudio(root);
        Require(!Directory.EnumerateFileSystemEntries(root, ".aura-*").Any(), "Temporary render files were left behind");

        // 5) Проверка UI на главной странице и в Клипах
        await CheckHomeSelectionUiAsync(elstClip, root);
        Console.WriteLine("PASS: OverviewPage hides SelectItem and ClipsPage ignores foreign ClipItem selection");
        Console.WriteLine("PASS E-19: ending filtered selection clears hidden cards, stale anchor and menu selection");
    }

    internal static Task RenderBy(string renderer, VideoSegment[] segments, string output, string? ffmpeg, int? targetMegabytes = null)
    {
        if (renderer == "libx264")
            return EditorIntegrityCheck.RenderLibx264Async(segments, output, ffmpeg!);
        if (renderer == "ffmpeg")
            return VideoAssembly.RenderFfmpegAsync(segments, output, ffmpeg!, targetMegabytes, null, CancellationToken.None);
        if (renderer == "windows")
            return VideoAssembly.RenderWindowsAsync(segments, output, targetMegabytes, null, CancellationToken.None);
        if (renderer == "fallback")
            return VideoAssembly.RenderWithVlcAsync(segments, output, targetMegabytes, null, CancellationToken.None);
        return VideoAssembly.RenderAsync(segments, output, null, targetMegabytes: targetMegabytes);
    }

    private static async Task<string> CreateAudioElstClipAsync(string root, string? ffmpeg)
    {
        string videoOnly = Path.Combine(root, "elst-video.mp4");
        await RenderSolidColorVideoAsync(videoOnly, 4.0, isWhite: false, ffmpeg);
        var info = await VideoAssembly.ReadInfoAsync(videoOnly);

        // Собираем исходник с помощью VideoSamples + Mp4ProgressiveWriter, либо из H.264 элементарного потока через Mp4Trim
        var (spsPps, frames, dts, cts, keys) = ExtractH264VideoSamples(videoOnly);
        var vFormat = new Mp4VideoFormat(Mp4VideoCodec.H264, info.Width, info.Height, spsPps) { FrameRate = 60 };
        var (aFormat, aFrames) = EncodeToneAac(2.5, t => 0.35 * Math.Sin(2 * Math.PI * 440 * t));

        string outPath = Path.Combine(root, "fixture-elst.mp4");
        using (var fs = File.Create(outPath))
        {
            Mp4ProgressiveWriter.Write(fs, vFormat, new RawSampleSource(frames, dts, cts, keys, 166_667),
                [new Mp4AudioInput(aFormat, aFrames, 15_000_000)]);
        }
        return outPath;
    }

    private static async Task<string> CreateAudioGapClipAsync(string root, string? ffmpeg)
    {
        string videoOnly = Path.Combine(root, "gap-video.mp4");
        await RenderSolidColorVideoAsync(videoOnly, 4.0, isWhite: false, ffmpeg);
        var info = await VideoAssembly.ReadInfoAsync(videoOnly);
        var (spsPps, frames, dts, cts, keys) = ExtractH264VideoSamples(videoOnly);
        var vFormat = new Mp4VideoFormat(Mp4VideoCodec.H264, info.Width, info.Height, spsPps) { FrameRate = 60 };

        // 47 кадров (1.0027 с) тишины + 94 кадра (2.0053 с) тона 880 Гц = 141 кадр
        var (aFormat, silentPart) = EncodeToneAac(1.0, _ => 0);
        var (_, tonePart) = EncodeToneAac(2.0, t => 0.35 * Math.Sin(2 * Math.PI * 880 * t));
        int gapIndex = silentPart.Count - 1;
        var allAudio = silentPart.Concat(tonePart).ToList();

        string rawPath = Path.Combine(root, "fixture-gap-raw.mp4");
        using (var fs = File.Create(rawPath))
        {
            Mp4ProgressiveWriter.Write(fs, vFormat, new RawSampleSource(frames, dts, cts, keys, 166_667),
                [new Mp4AudioInput(aFormat, allAudio, 0)]);
        }

        // Патчим stts второй дорожки: кадр перед тоном получает длительность 48000 (1 с разрыва)
        byte[] bytes = File.ReadAllBytes(rawPath);
        byte[] patched = PatchSecondTrackSttsGap(bytes, gapIndex, allAudio.Count, 48000 + 1024);
        string gapPath = Path.Combine(root, "fixture-gap.mp4");
        File.WriteAllBytes(gapPath, patched);
        return gapPath;
    }

    private static async Task<string> CreateVfrClipAsync(string root, string? ffmpeg)
    {
        // Генерируем 3.0 с 60 fps: 0..1.0 с (60 кадров) чёрного + 2.0 с (120 кадров) белого
        // и патчим stts так, чтобы первые 60 кадров длились по 2/60 с = 2.0 с (30 fps),
        // а следующие 120 кадров — по 1/60 с = 2.0 с (60 fps). Итого 4.0 с VFR.
        string partBlack = Path.Combine(root, "vfr-black.mp4");
        string partWhite = Path.Combine(root, "vfr-white.mp4");
        await RenderSolidColorVideoAsync(partBlack, 1.0, isWhite: false, ffmpeg);
        await RenderSolidColorVideoAsync(partWhite, 2.0, isWhite: true, ffmpeg);

        string joined = Path.Combine(root, "vfr-joined.mp4");
        await VideoAssembly.RenderAsync([
            new VideoSegment(partBlack, TimeSpan.Zero, TimeSpan.FromSeconds(1.0)),
            new VideoSegment(partWhite, TimeSpan.Zero, TimeSpan.FromSeconds(2.0)),
        ], joined, ffmpeg);

        var info = await VideoAssembly.ReadInfoAsync(joined);
        var (spsPps, frames, dts, cts, keys) = ExtractH264VideoSamples(joined);
        // Берём ровно 180 кадров (60 чёрных + 120 белых) и растягиваем первые 60 вдвое
        int n = Math.Min(frames.Count, 180);
        int blackFrames = Math.Min(60, n / 3);
        var vfrDts = new long[n];
        var vfrCts = new long[n];
        long cursor = 0;
        for (int i = 0; i < n; i++)
        {
            vfrDts[i] = cursor;
            vfrCts[i] = cts[i];
            cursor += i < blackFrames ? 333_333 : 166_667;
        }
        var vFormat = new Mp4VideoFormat(Mp4VideoCodec.H264, info.Width, info.Height, spsPps) { FrameRate = 0 };
        var (aFormat, audioFrames) = EncodeToneAac(4.0, t => t >= 2.0 ? 0.35 * Math.Sin(2 * Math.PI * 440 * t) : 0);

        string vfrPath = Path.Combine(root, "fixture-vfr.mp4");
        using (var fs = File.Create(vfrPath))
        {
            Mp4ProgressiveWriter.Write(fs, vFormat,
                new RawSampleSource(frames.Take(n).ToList(), vfrDts, vfrCts, keys.Take(n).ToList(), 166_667),
                [new Mp4AudioInput(aFormat, audioFrames, 0)]);
        }
        return vfrPath;
    }

    private static async Task RenderSolidColorVideoAsync(string path, double seconds, bool isWhite, string? ffmpeg)
    {
        if (ffmpeg is not null)
        {
            string color = isWhite ? "white" : "black";
            var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (string arg in new[]
            {
                "-y", "-hide_banner", "-v", "error",
                "-filter_complex", $"color=c={color}:s=320x180:r=60:d={seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}[v]",
                "-map", "[v]", "-c:v", Ffmpeg.SelectVideoEncoder(ffmpeg), "-pix_fmt", "yuv420p", "-g", "30", "-bf", "0", "-b:v", "800k", "-f", "mp4", path
            }) start.ArgumentList.Add(arg);
            using var p = Process.Start(start)!;
            string err = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode == 0) return;
        }

        var comp = new MediaComposition();
        var col = isWhite ? Windows.UI.Color.FromArgb(255, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 0, 0, 0);
        comp.Clips.Add(MediaClip.CreateFromColor(col, TimeSpan.FromSeconds(seconds)));
        var dir = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
        var file = await dir.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting);
        var profile = Windows.Media.MediaProperties.MediaEncodingProfile.CreateMp4(Windows.Media.MediaProperties.VideoEncodingQuality.Vga);
        profile.Video.Width = 320; profile.Video.Height = 180;
        profile.Video.FrameRate.Numerator = 60; profile.Video.FrameRate.Denominator = 1;
        var res = await comp.RenderToFileAsync(file, MediaTrimmingPreference.Precise, profile);
        Require(res == Windows.Media.Transcoding.TranscodeFailureReason.None, "Solid color fixture failed: " + res);
    }

    internal static (Mp4AudioFormat Format, List<byte[]> Frames) EncodeToneAac(double seconds, Func<double, double> sampleAt)
    {
        const int rate = 48000;
        const int channels = 2;
        int totalSamples = (int)Math.Round(seconds * rate);
        var frames = new List<byte[]>();
        using var enc = new AacEncoder(channels, 192_000);
        enc.FrameReady += (frame, _) => frames.Add(frame.ToArray());
        var pcm = new float[480 * channels];
        for (int pos = 0; pos < totalSamples; pos += 480)
        {
            int count = Math.Min(480, totalSamples - pos);
            Array.Clear(pcm);
            for (int i = 0; i < count; i++)
            {
                float v = (float)sampleAt((pos + i) / (double)rate);
                pcm[i * 2] = v;
                pcm[i * 2 + 1] = v;
            }
            enc.Encode(pcm.AsSpan(0, count * channels), count, pos * 10_000_000L / rate);
        }
        // Добираем хвост AAC-кадра тишиной
        Array.Clear(pcm);
        for (int i = 0; i < 4; i++) enc.Encode(pcm, 480, (totalSamples + i * 480L) * 10_000_000L / rate);
        var format = new Mp4AudioFormat(rate, channels, enc.AudioSpecificConfig, 192_000, "Game audio");
        return (format, frames);
    }

    private static (byte[] AvcC, List<byte[]> AnnexBFrames, long[] Dts, long[] Cts, List<bool> Keys) ExtractH264VideoSamples(string mp4Path)
    {
        byte[] file = File.ReadAllBytes(mp4Path);
        using var ms = new MemoryStream(file);
        byte[] moov = (byte[])typeof(Mp4Keyframes).GetMethod("ReadTopLevel", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [ms, "moov"])!;
        var tracksObj = (System.Collections.IEnumerable)typeof(Mp4Trim).GetMethod("ReadTracks", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [moov])!;
        object track = tracksObj.Cast<object>().First(t => !(bool)t.GetType().GetField("Audio")!.GetValue(t)!);
        var tt = track.GetType();
        byte[] stsd = (byte[])tt.GetField("Stsd")!.GetValue(track)!;
        int timescale = (int)tt.GetField("Timescale")!.GetValue(track)!;
        long[] offsets = (long[])tt.GetField("Offsets")!.GetValue(track)!;
        int[] sizes = (int[])tt.GetField("Sizes")!.GetValue(track)!;
        long[] trackDts = (long[])tt.GetField("Dts")!.GetValue(track)!;
        int[] trackCts = (int[])tt.GetField("Cts")!.GetValue(track)!;
        bool[] trackKey = (bool[])tt.GetField("Key")!.GetValue(track)!;

        int avcCIdx = stsd.AsSpan().IndexOf("avcC"u8);
        Require(avcCIdx >= 4, "avcC not found in fixture");
        int avcCSize = (int)BinaryPrimitives.ReadUInt32BigEndian(stsd.AsSpan(avcCIdx - 4));
        byte[] avcC = stsd.AsSpan(avcCIdx + 4, avcCSize - 8).ToArray();

        int n = sizes.Length;
        var frames = new List<byte[]>(n);
        var dts = new long[n];
        var cts = new long[n];
        var keys = new List<bool>(n);
        for (int i = 0; i < n; i++)
        {
            var avccSample = file.AsSpan((int)offsets[i], sizes[i]);
            frames.Add(AvccToAnnexB(avccSample));
            dts[i] = trackDts[i] * 10_000_000L / timescale;
            cts[i] = trackCts[i] * 10_000_000L / timescale;
            keys.Add(trackKey[i]);
        }
        return (avcC, frames, dts, cts, keys);
    }

    private static byte[] AvccToAnnexB(ReadOnlySpan<byte> avcc)
    {
        var outBytes = new MemoryStream(avcc.Length + 16);
        int pos = 0;
        while (pos + 4 <= avcc.Length)
        {
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(avcc.Slice(pos, 4));
            pos += 4;
            if (len <= 0 || pos + len > avcc.Length) break;
            outBytes.Write([0, 0, 0, 1]);
            outBytes.Write(avcc.Slice(pos, len));
            pos += len;
        }
        return outBytes.ToArray();
    }

    internal static List<float> DecodeAudioPcm(string mp4Path, out int sampleRate)
    {
        var clip = Mp4Trim.ReadAudio(mp4Path).Single();
        sampleRate = clip.SampleRate;
        var pcm = new List<float>();
        if (clip.StartSeconds > 0.005)
        {
            int leadZeros = (int)Math.Round(clip.StartSeconds * clip.SampleRate) * clip.Channels;
            pcm.AddRange(Enumerable.Repeat(0f, leadZeros));
        }
        using var dec = new AacDecoder(clip.SampleRate, clip.Channels, clip.Config);
        for (int i = 0; i < clip.Frames.Count; i++)
            dec.Decode(clip.Frames[i], (long)i * Mp4AudioFormat.FrameSamples * 10_000_000 / clip.SampleRate, pcm);
        return pcm;
    }

    internal static double Amplitude(IReadOnlyList<float> pcm, int channels, int sampleRate, int frequency, double atSeconds)
    {
        int start = (int)(atSeconds * sampleRate);
        int length = sampleRate / 5;
        if (start + length >= pcm.Count / channels) return 0;
        double sin = 0, cos = 0;
        for (int i = 0; i < length; i++)
        {
            double sample = pcm[(start + i) * channels];
            double phase = 2 * Math.PI * frequency * i / sampleRate;
            sin += sample * Math.Sin(phase);
            cos += sample * Math.Cos(phase);
        }
        return 2 * Math.Sqrt(sin * sin + cos * cos) / length;
    }

    private static async Task<byte> SampleLumaAsync(string mp4Path, double atSeconds)
    {
        var comp = new MediaComposition();
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(mp4Path));
        comp.Clips.Add(await MediaClip.CreateFromFileAsync(file));
        using var stream = await comp.GetThumbnailAsync(TimeSpan.FromSeconds(atSeconds), 64, 36, VideoFramePrecision.NearestFrame);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
        long sum = 0;
        int count = pixels.Length / 4;
        for (int i = 0; i < pixels.Length; i += 4)
            sum += (pixels[i] + pixels[i + 1] + pixels[i + 2]) / 3;
        return (byte)(sum / Math.Max(1, count));
    }

    private static void CheckFilteredSelection(Aura.Views.ClipsPage page, string sample, string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var type = page.GetType();
        T Field<T>(string name) => (T)type.GetField(name, flags)!.GetValue(page)!;
        object? Call(string name, params object?[] args) => type.GetMethod(name, flags)!.Invoke(page, args);
        void Filter(string query)
        {
            Field<TextBox>("SearchBox").Text = query;
            Call("Render", true);
        }
        var first = new ClipItem(sample, root);
        string additional = Path.Combine(root, "selectable-recording.mp4");
        File.Copy(sample, additional);
        var second = new ClipItem(additional, root);
        Field<List<ClipItem>>("_all").AddRange([first, second]);
        // The synthetic catalogue is already loaded. Activate the page through the
        // same lifecycle as the main window, without reading any personal folders.
        type.GetField("_loaded", flags)!.SetValue(page, true);
        Filter("");
        Require(Field<bool>("_renderPending") && Field<List<ClipItem>>("_shown").Count == 0,
            "Hidden page rebuilt its catalogue");
        page.SetActive(true);
        Require(Field<List<ClipItem>>("_shown").Count == 2, "Activation did not apply pending results");
        Call("ToggleSelection", second);
        Call("ToggleSelection", first);
        Require(ReferenceEquals(Field<ClipItem?>("_anchor"), first), "First selection did not set the anchor");
        page.SetActive(false);
        Filter("selectable-recording");
        Require(ReferenceEquals(Field<ClipItem?>("_anchor"), first), "Hidden page changed the selection");
        page.SetActive(true);
        Require(Field<List<ClipItem>>("_shown").SequenceEqual([second]) && Field<ClipItem?>("_anchor") is null,
            "Filter did not hide the selection anchor");
        Call("ClearSelection"); // Shared action for Done and Escape.
        Filter("");
        Require(!first.IsSelected && !second.IsSelected && ((List<ClipItem>)Call("SelectedItems")!).Count == 0,
            "A filtered selection remained in the menu after Done");
        Call("ToggleSelection", first);
        Filter("selectable-recording");
        Filter("");
        Require(!first.IsSelected && !Field<bool>("_selecting"), "Empty selection failed to exit selection mode");
        Call("ToggleSelection", second);
        Require(((List<ClipItem>)Call("SelectedItems")!).SequenceEqual([second]), "Old selection returned on next toggle");
        Call("ClearSelection");
        page.SetActive(false);
    }

    private static async Task CheckHomeSelectionUiAsync(string sampleMp4, string root)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    foreach (string resource in new[] { "Palette.Dark", "Icons", "Base", "Controls", "Clips" })
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        { Source = new Uri($"/Aura;component/Theme/{resource}.xaml", UriKind.Relative) });
                }
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                        var overview = new Aura.Views.OverviewPage();
                        var clips = new Aura.Views.ClipsPage();
                        var foreignClip = new ClipItem(sampleMp4, root);

                        // Проверяем, что ClipsPage игнорирует чужой ClipItem при событии SelectRequested
                        typeof(Aura.Views.ClipsPage).GetMethod("ToggleSelection", flags)!.Invoke(clips, [foreignClip]);
                        Require(!foreignClip.IsSelected, "ClipsPage.ToggleSelection marked a ClipItem not in _shown");
                        CheckFilteredSelection(clips, sampleMp4, root);

                        // Проверяем, что OverviewPage скрывает SelectItem в контекстном меню карточки
                        var selectItem = new MenuItem { Name = "SelectItem" };
                        var manySep = new Separator { Name = "ManySeparator" };
                        var deleteMany = new MenuItem { Name = "DeleteManyItem" };
                        var vegasItem = new MenuItem { Name = "VegasItem" };
                        var menu = new ContextMenu();
                        menu.Items.Add(selectItem);
                        menu.Items.Add(manySep);
                        menu.Items.Add(deleteMany);
                        menu.Items.Add(vegasItem);
                        var card = new Button { DataContext = foreignClip, ContextMenu = menu };
                        var args = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs), flags, null, [card, true], null)!;
                        typeof(Aura.Views.OverviewPage).GetMethod("Card_ContextMenuOpening", flags)!.Invoke(overview, [card, args]);
                        Require(selectItem.Visibility == Visibility.Collapsed &&
                                manySep.Visibility == Visibility.Collapsed &&
                                deleteMany.Visibility == Visibility.Collapsed,
                            "OverviewPage did not collapse selection context menu items");
                        tcs.SetResult();
                    }
                    catch (Exception ex) { tcs.SetException(ex); }
                    finally { if (Application.Current is not null) dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
                });
                if (Application.Current?.Dispatcher.HasShutdownStarted == false)
                    System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
        thread.Join(5000);
    }

    private sealed class RawSampleSource(IReadOnlyList<byte[]> frames, long[] dts, long[] cts, IReadOnlyList<bool> keys, long lastDuration) : IMp4VideoSource
    {
        public int Count => frames.Count;
        public ReadOnlySpan<byte> Data(int index) => frames[index];
        public long Pts(int index) => dts[index] + cts[index];
        public long Dts(int index) => dts[index];
        public bool IsKeyframe(int index) => keys[index];
        public long LastDuration => lastDuration;
    }

    private static byte[] PatchSecondTrackSttsGap(byte[] file, int gapIndex, int totalSamples, uint gapDuration)
    {
        int FindBox(byte[] buf, int s, int e, string t)
        {
            int p = s;
            while (p + 8 <= e)
            {
                int sz = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p));
                if (Encoding.ASCII.GetString(buf, p + 4, 4) == t) return p;
                p += sz;
            }
            throw new InvalidOperationException("Box not found: " + t);
        }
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

        // 3 записи stts: 16 байт заголовка + 3 * 8 = 40 байт
        byte[] newStts = new byte[40];
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(0), 40);
        "stts"u8.CopyTo(newStts.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(12), 3);
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(16), (uint)gapIndex);
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(20), 1024);
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(24), 1);
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(28), gapDuration);
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(32), (uint)(totalSamples - gapIndex - 1));
        BinaryPrimitives.WriteUInt32BigEndian(newStts.AsSpan(36), 1024);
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
        int newMoovSize = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(moovPos));
        int tPos = moovPos + 8;
        while (tPos + 8 <= moovPos + newMoovSize)
        {
            int sz = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(tPos));
            if (Encoding.ASCII.GetString(result, tPos + 4, 4) == "trak")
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

    private static void Require(bool value, string message) { if (!value) throw new Exception(message); }
}
