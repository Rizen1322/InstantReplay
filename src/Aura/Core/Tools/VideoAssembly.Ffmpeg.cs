using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Aura.Core.Logging;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;

namespace Aura.Core.Tools;

internal sealed class H264UnavailableException(string reason) : InvalidOperationException(reason);

public static partial class VideoAssembly
{
    private readonly record struct BinaryVersion(string Path, long Size, DateTime Written);
    private readonly record struct EncoderStatus(bool Usable, long ExpiresAt);
    private static readonly ConcurrentDictionary<(BinaryVersion Binary, string Encoder), EncoderStatus> EncoderProbes = new();
    private static readonly ConcurrentDictionary<BinaryVersion, bool> LegacyFilterScriptCache = new();

    internal sealed record RenderInput(string Path, TimeSpan Start, TimeSpan Duration, string? Codec, bool Video);
    internal sealed record FfmpegPlan(IReadOnlyList<RenderInput> Inputs, string Graph, double Duration, uint? Bitrate,
        int Width, int Height, bool UseCuda, bool HasAudio);
    private sealed record FfmpegResult(int ExitCode, string[] Errors);

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    internal static async Task<FfmpegPlan> PlanFfmpegAsync(IReadOnlyList<VideoSegment> segments, int? targetMegabytes,
        double bitrateScale, CancellationToken ct)
    {
        var infos = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
        var videoStart = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in SourcePaths(segments))
        {
            infos[path] = await ReadInfoAsync(path, ct).ConfigureAwait(false);
            if (Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                videoStart[path] = Mp4Trim.InspectTimings(path, ct).FirstOrDefault(t => !t.Audio)?.EmptySeconds ?? 0;
        }
        var inputs = new List<RenderInput>();
        foreach (var segment in segments)
        {
            var info = infos[segment.Path];
            if (segment.Start >= info.Duration || segment.End > info.Duration + TimeSpan.FromMilliseconds(100))
                throw new InvalidDataException(Loc.Text("Границы фрагмента выходят за конец видео.", "Segment extends beyond the end of the video."));
            // Перемотка перед первым видеокадром может перескочить к нему
            // вместе с звуком. Внутри пустой правки режем звук фильтром.
            var seek = videoStart.GetValueOrDefault(segment.Path) > segment.Start.TotalSeconds ? TimeSpan.Zero : segment.Start;
            inputs.Add(new(Path.GetFullPath(segment.Path), seek, segment.End - seek, info.VideoCodec, true));
        }
        var first = infos[segments[0].Path];
        var sounds = ResolveSounds(segments, path => infos[path].AudioTracks);
        double videoDuration = segments.Sum(s => s.Gap.TotalSeconds + s.Duration.TotalSeconds);
        double duration = Math.Max(videoDuration, sounds.Where(s => !s.Removed).Select(s => s.Finish.TotalSeconds).DefaultIfEmpty(0).Max());
        uint? bitrate = targetMegabytes is int limit ? TargetBitrate(limit, duration, bitrateScale) : null;
        var (width, height) = OutputSize(first.Width, first.Height, bitrate);
        double fps = Math.Max(first.Fps, Math.Ceiling(1 / segments.Min(s => s.Duration.TotalSeconds)));
        var graph = BuildVideoGraph(segments, infos, videoStart, width, height, fps, duration);
        var audible = sounds.Where(s => s.Gain > 0).ToArray();
        if (audible.Length > 0) AppendAudioGraph(graph, inputs, segments, infos, videoStart, audible, duration);
        else graph.Append("[silence]anullsink"); // Внутренние часы concat не должны стать выходной дорожкой.
        return new(inputs, graph.ToString(), duration, bitrate, width, height, segments.Count == 1 && videoDuration > 15,
            audible.Length > 0);
    }

    private static StringBuilder BuildVideoGraph(IReadOnlyList<VideoSegment> segments,
        IReadOnlyDictionary<string, VideoFileInfo> infos, IReadOnlyDictionary<string, double> videoStart,
        int width, int height, double fps, double duration)
    {
        var graph = new StringBuilder();
        var parts = new StringBuilder();
        int pieces = 0;
        long frame = 0;
        double finish = 0;
        string rate = Number(fps);
        string black = $"color=c=black:s={width}x{height}:r={rate},format=yuv420p,setsar=1";

        void AppendPicture(string filter, double end)
        {
            // Округление на общей шкале ограничивает ошибку всей сборки одним кадром.
            long endFrame = (long)Math.Round(end * fps, MidpointRounding.AwayFromZero);
            if (endFrame <= frame) return;
            long samples = (long)Math.Round(endFrame * 48000 / fps) - (long)Math.Round(frame * 48000 / fps);
            graph.Append($"{filter},trim=end_frame={endFrame - frame}[v{pieces}];");
            graph.Append($"anullsrc=r=48000:cl=stereo,atrim=end_sample={samples}[clock{pieces}];");
            parts.Append($"[v{pieces}][clock{pieces}]");
            frame = endFrame;
            pieces++;
        }

        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var source = infos[segment.Path];
            double empty = Math.Clamp(videoStart.GetValueOrDefault(segment.Path) - segment.Start.TotalSeconds,
                0, segment.Duration.TotalSeconds);
            finish += segment.Gap.TotalSeconds;
            AppendPicture(black, finish + empty);
            finish += segment.Duration.TotalSeconds;
            if (empty >= segment.Duration.TotalSeconds) continue;
            string resize = !source.Anamorphic && source.Width == width && source.Height == height ? "" :
                $"scale='max(2,2*trunc(min({width},{height}*dar)/2))':'max(2,2*trunc(min({height},{width}/dar)/2))',pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,";
            // Пауза уже нарисована чёрным. fps со start_time=0 не должен
            // заполнять её первым кадром, а начало звука остаётся независимым.
            if (empty > 0) resize = "setpts=PTS-STARTPTS," + resize;
            AppendPicture(VideoSyncTiming.BuildFfmpegVideoFilter(i, resize, rate), finish);
        }
        AppendPicture(black, duration);
        graph.Append(parts).Append($"concat=n={pieces}:v=1:a=1[vbase][silence];[vbase]fps={rate}:start_time=0,trim=end_frame={frame}[v];");
        return graph;
    }

    private static void AppendAudioGraph(StringBuilder graph, List<RenderInput> inputs,
        IReadOnlyList<VideoSegment> segments, IReadOnlyDictionary<string, VideoFileInfo> infos,
        IReadOnlyDictionary<string, double> videoStart, IReadOnlyList<AssemblySound> audible, double duration)
    {
        for (int i = 0; i < audible.Count; i++)
        {
            var sound = audible[i];
            var info = infos[sound.Path];
            if (sound.Track >= info.AudioTracks || sound.Start >= info.Duration || sound.End > info.Duration + TimeSpan.FromMilliseconds(100))
                throw new InvalidDataException(Loc.Text("Звуковой фрагмент выходит за границы исходника.", "Audio segment extends beyond the source file."));
            var owner = segments[sound.Owner];
            string path = Path.GetFullPath(sound.Path);
            string source;
            if (!sound.Detached && path.Equals(inputs[sound.Owner].Path, StringComparison.OrdinalIgnoreCase) &&
                sound.Start >= owner.Start && sound.End <= owner.End)
            {
                var seek = inputs[sound.Owner].Start;
                source = VideoSyncTiming.BuildFfmpegSameInputAudioFilter(sound.Owner, sound.Track,
                    (sound.Start - seek).TotalSeconds, (sound.End - seek).TotalSeconds);
            }
            else
            {
                var seek = videoStart.GetValueOrDefault(sound.Path) > sound.Start.TotalSeconds ? TimeSpan.Zero : sound.Start;
                source = seek == sound.Start
                    ? VideoSyncTiming.BuildFfmpegExtraAudioFilter(inputs.Count, sound.Track, sound.Duration.TotalSeconds)
                    : VideoSyncTiming.BuildFfmpegSameInputAudioFilter(inputs.Count, sound.Track,
                        sound.Start.TotalSeconds, sound.End.TotalSeconds);
                inputs.Add(new(path, seek, sound.End - seek, null, false));
            }
            graph.Append($"{source},{VideoSyncTiming.BuildFfmpegAudioPostFilter(sound.Gain, sound.Position.TotalMilliseconds)}[a{i}];");
        }
        graph.Append("[silence]");
        for (int i = 0; i < audible.Count; i++) graph.Append($"[a{i}]");
        graph.Append($"amix=inputs={audible.Count + 1}:duration=longest:normalize=0,");
        if (audible.Count > 1) graph.Append(VideoSyncTiming.MixLimiter).Append(',');
        graph.Append($"apad,atrim=duration={Number(duration)},asetpts=PTS-STARTPTS[a]");
    }

    private static ProcessStartInfo FfmpegProcess(string ffmpeg, IEnumerable<string> arguments)
    {
        string path = ExecutableTrust.RequireProtected(ffmpeg);
        string directory = Path.GetDirectoryName(path)!;
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8, WorkingDirectory = directory,
            Environment = { ["PATH"] = directory + Path.PathSeparator + Environment.SystemDirectory }
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return start;
    }

    internal static string[] FfmpegArguments(FfmpegPlan plan, string encoder, string script, string output, bool legacy)
    {
        List<string> args = ["-nostdin", "-hide_banner", "-n", "-progress", "pipe:1", "-nostats"];
        foreach (var input in plan.Inputs)
        {
            if (input.Video && encoder == "h264_nvenc" && plan.UseCuda && Path.GetExtension(input.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                args.AddRange(["-hwaccel", "cuda"]);
            else if (string.Equals(input.Codec, "av01", StringComparison.OrdinalIgnoreCase))
                args.AddRange(["-hwaccel", "d3d11va"]);
            if (input.Start > TimeSpan.Zero) args.AddRange(["-ss", Number(input.Start.TotalSeconds)]);
            args.AddRange(["-t", Number(input.Duration.TotalSeconds), "-i", input.Path]);
        }
        args.AddRange([legacy ? "-filter_complex_script" : "-/filter_complex", script, "-map", "[v]"]);
        if (plan.HasAudio) args.AddRange(["-map", "[a]", "-c:a", "aac", "-b:a", "128k"]);
        else args.Add("-an");
        args.AddRange(EncoderOptions(encoder, plan.Bitrate));
        args.AddRange(["-pix_fmt", "yuv420p", "-movflags", "+faststart", "-f", "mp4", output]);
        return args.ToArray();
    }

    private static IEnumerable<string> EncoderOptions(string encoder, uint? bitrate)
    {
        List<string> args = ["-c:v", encoder];
        switch (encoder)
        {
            case "h264_nvenc":
                args.AddRange(["-preset", "p4", "-tune", "hq", "-rc", "vbr", "-spatial-aq", "1"]);
                if (bitrate is null) args.AddRange(["-cq", "19", "-b:v", "0"]);
                break;
            case "h264_qsv":
                args.AddRange(["-preset", "veryfast", "-profile:v", "high"]);
                if (bitrate is null) args.AddRange(["-global_quality", "20"]);
                break;
            case "h264_amf":
                args.AddRange(["-quality", "balanced", "-profile:v", "high"]);
                if (bitrate is null) args.AddRange(["-rc", "cqp", "-qp_i", "20", "-qp_p", "22"]);
                else args.AddRange(["-rc", "vbr_peak"]);
                break;
            case "libx264":
                args.AddRange(["-preset", "veryfast"]);
                if (bitrate is null) args.AddRange(["-crf", "18"]);
                break;
            default: throw new NotSupportedException($"H.264: {encoder}");
        }
        if (bitrate is uint limit)
        {
            bool nvenc = encoder == "h264_nvenc";
            args.AddRange(["-b:v", Number((uint)(limit * (nvenc ? .96 : .95))),
                "-maxrate", Number((uint)(limit * (nvenc ? 1.04 : 1))), "-bufsize", Number((uint)(limit * (nvenc ? 1.5 : 1)))]);
        }
        return args;
    }

    private static async Task<FfmpegResult> ExecuteFfmpegAsync(ProcessStartInfo start, double duration,
        IProgress<double>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException(Loc.Text("Не удалось запустить ffmpeg.", "Could not start FFmpeg."));
        var errors = new Queue<string>();
        async Task ReadErrors()
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                errors.Enqueue(line);
                if (errors.Count > 40) errors.Dequeue();
            }
        }
        await using var updates = RenderProgress.Create(progress);
        async Task ReadProgress()
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out long micros))
                    updates?.Report(Math.Clamp(micros / 1_000_000.0 / duration, 0, .99));
        }
        var readers = Task.WhenAll(ReadErrors(), ReadProgress());
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await readers.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await Ffmpeg.StopAsync(process, readers).ConfigureAwait(false);
            throw;
        }
        ct.ThrowIfCancellationRequested();
        return new(process.ExitCode, errors.ToArray());
    }

    // -encoders сообщает лишь состав сборки. Два чёрных кадра проверяют
    // устройство и драйвер без чтения пользовательского материала.
    private static async Task<bool> ProbeEncoderAsync(BinaryVersion binary, string encoder, CancellationToken ct)
    {
        if (EncoderProbes.TryGetValue((binary, encoder), out var known) && Environment.TickCount64 < known.ExpiresAt)
            return known.Usable;
        string output = Path.Combine(Path.GetTempPath(), $".aura-probe-{Guid.NewGuid():N}.mp4");
        bool usable;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var start = FfmpegProcess(binary.Path,
                ["-nostdin", "-n", "-v", "error", "-filter_complex",
                "color=c=black:s=320x180:r=30:d=0.1,format=yuv420p[v]", "-map", "[v]",
                ..EncoderOptions(encoder, null), "-frames:v", "2", "-f", "mp4", output]);
            var result = await ExecuteFfmpegAsync(start, .1, null, timeout.Token).ConfigureAwait(false);
            usable = result.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0;
            if (!usable) Log.Info("Editor", $"Проверка {encoder}: {string.Join(" ", result.Errors.TakeLast(2))}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warn("Editor", $"Проверка {encoder} превысила 8 секунд.");
            usable = false;
        }
        finally { DeleteTemporary(output); }
        EncoderProbes[(binary, encoder)] = new(usable, Environment.TickCount64 + (usable ? 600_000 : 45_000));
        return usable;
    }

    internal static async Task<string?> FirstWorkingH264Async(IReadOnlyList<string> candidates, Func<string, Task<bool>> probe,
        Func<string, Task<bool>> render, CancellationToken ct)
    {
        foreach (string encoder in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!await probe(encoder).ConfigureAwait(false)) continue;
            ct.ThrowIfCancellationRequested();
            if (await render(encoder).ConfigureAwait(false)) return encoder;
        }
        ct.ThrowIfCancellationRequested();
        return null;
    }

    internal static async Task RenderFfmpegAsync(IReadOnlyList<VideoSegment> segments, string temp, string ffmpeg,
        int? targetMegabytes, IProgress<double>? progress, CancellationToken ct, bool legacyScript = false,
        bool softwareEncoder = false, double bitrateScale = 0.90)
    {
        var file = new FileInfo(ExecutableTrust.RequireProtected(ffmpeg));
        var binary = new BinaryVersion(file.FullName, file.Length, file.LastWriteTimeUtc);
        var encoders = await Task.Run(() => Ffmpeg.VideoEncoders(binary.Path, softwareEncoder), ct).ConfigureAwait(false);
        var plan = await PlanFfmpegAsync(segments, targetMegabytes, bitrateScale, ct).ConfigureAwait(false);
        string script = temp + ".filters.txt";
        using var scriptLock = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try
        {
            scriptLock.Write(new UTF8Encoding(false).GetBytes(plan.Graph));
            scriptLock.Flush();
            if (await FirstWorkingH264Async(encoders, encoder => ProbeEncoderAsync(binary, encoder, ct),
                encoder => RenderWithEncoderAsync(binary, plan, encoder, script, temp, legacyScript, progress, ct), ct).ConfigureAwait(false) is null)
                throw new H264UnavailableException(Loc.Text("В FFmpeg нет рабочего кодировщика H.264.", "No usable H.264 encoder in FFmpeg."));
        }
        finally
        {
            scriptLock.Dispose();
            DeleteTemporary(script);
        }
    }

    private static async Task<bool> RenderWithEncoderAsync(BinaryVersion binary, FfmpegPlan plan, string encoder, string script,
        string temp, bool legacy, IProgress<double>? progress, CancellationToken ct)
    {
        Log.Info("Editor", $"FFmpeg: {encoder}, {plan.Width}×{plan.Height}");
        legacy |= LegacyFilterScriptCache.GetValueOrDefault(binary);
        while (true)
        {
            var start = FfmpegProcess(binary.Path, FfmpegArguments(plan, encoder, script, temp, legacy));
            var result = await ExecuteFfmpegAsync(start, plan.Duration, progress, ct).ConfigureAwait(false);
            if (result.ExitCode == 0 && File.Exists(temp) && new FileInfo(temp).Length > 0) return true;
            File.Delete(temp);
            if (!legacy && result.Errors.Any(e => e.Contains("Unrecognized option", StringComparison.OrdinalIgnoreCase) &&
                e.Contains("/filter_complex", StringComparison.OrdinalIgnoreCase)))
            {
                LegacyFilterScriptCache[binary] = legacy = true;
                continue;
            }
            if (result.Errors.FirstOrDefault(e =>
                e.Contains("no decoder found", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("Decoder not found", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("Demuxer not found", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("Cannot find a decoder", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("Failed to get pixel format", StringComparison.OrdinalIgnoreCase) ||
                e.Contains("Hardware is lacking", StringComparison.OrdinalIgnoreCase)) is string missing)
                throw new FfmpegDecoderMissingException(missing.Trim());
            if (result.Errors.Any(e => e.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)))
                throw new IOException(Loc.Text("Недостаточно места для экспорта.", "Not enough space for export."));
            Log.Warn("Editor", $"Сбой FFmpeg с {encoder}: {string.Join(" ", result.Errors.TakeLast(4))}");
            EncoderProbes.TryRemove((binary, encoder), out _);
            return false;
        }
    }
}
