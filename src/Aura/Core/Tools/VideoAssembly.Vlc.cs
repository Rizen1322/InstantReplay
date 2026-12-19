using System.Globalization;
using System.Text;
using Aura.Core.Saving.Mp4;
using LibVLCSharp.Shared;

namespace Aura.Core.Tools;

public static partial class VideoAssembly
{
    private static readonly Lazy<LibVLC> TranscodeEngine = new(() =>
    {
        LibVLCSharp.Shared.Core.Initialize();
        return new LibVLC("--quiet", "--no-lua", "--no-sout-display", "--avcodec-hw=none");
    });

    private static readonly Lazy<LibVLC> AudioTranscodeEngine = new(() =>
    {
        LibVLCSharp.Shared.Core.Initialize();
        return new LibVLC("--quiet", "--no-lua", "--no-sout-display");
    });

    private static async Task RenderWithVlcAsync(IReadOnlyList<VideoSegment> segments, string temp,
        int? targetMegabytes, IProgress<double>? progress, CancellationToken ct, double bitrateScale = 0.90)
    {
        string work = Path.Combine(Path.GetDirectoryName(temp)!, ".aura-normalize-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var parts = new VideoSegment[segments.Count];
        var files = new List<string>();
        try
        {
            var nativeCompatible = new bool[segments.Count];
            var srcInfos = new VideoFileInfo[segments.Count];
            for (int i = 0; i < segments.Count; i++)
            {
                srcInfos[i] = await ReadInfoAsync(segments[i].Path, ct);
                if (!string.Equals(Path.GetExtension(segments[i].Path), ".mp4", StringComparison.OrdinalIgnoreCase)) continue;
                nativeCompatible[i] = srcInfos[i].VideoCodec?.ToLowerInvariant() is "h264" or "avc1" or "avc3" or "mp4v";
            }
            bool skipCompatible = nativeCompatible.Any(c => !c);
            int toNormalize = Enumerable.Range(0, segments.Count).Count(i => !(skipCompatible && nativeCompatible[i]));
            int maxParallel = toNormalize > 1 ? Math.Clamp(Environment.ProcessorCount / 4, 1, 2) : 1;
            int threadsPerJob = Math.Clamp(Environment.ProcessorCount / maxParallel, 2, 8);
            var segmentProgress = new double[segments.Count];
            object progressLock = new();
            void ReportSegment(int idx, double value)
            {
                double total;
                lock (progressLock)
                {
                    segmentProgress[idx] = Math.Clamp(value, 0, 1);
                    total = segmentProgress.Sum() / segments.Count * 0.5;
                }
                progress?.Report(total);
            }
            using var gate = new SemaphoreSlim(maxParallel, maxParallel);
            var normalizeTasks = new Task[segments.Count];
            for (int i = 0; i < segments.Count; i++)
            {
                int index = i;
                normalizeTasks[index] = Task.Run(async () =>
                {
                    var segment = segments[index];
                    if (skipCompatible && nativeCompatible[index])
                    {
                        parts[index] = segment;
                        ReportSegment(index, 1);
                        return;
                    }
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        string source = segment.Path;
                        TimeSpan? stop = segment.End;
                        TimeSpan progressSpan = segment.End;
                        double? prePrefix = null;
                        double preAnchor = 0;
                        TimeSpan? nonMp4Start = null;
                        // Вырезаем нужный кусок по ключевым кадрам до VLC: иначе при монтаже
                        // конца двухминутной записи VLC перекодирует все две минуты с начала.
                        if (string.Equals(Path.GetExtension(source), ".mp4", StringComparison.OrdinalIgnoreCase))
                        {
                            string cut = Path.Combine(work, index.ToString(CultureInfo.InvariantCulture) + ".cut.mp4");
                            lock (files) files.Add(cut);
                            try
                            {
                                double anchor = await Task.Run(() => Mp4Trim.CutWithAnchor(source, cut, segment.Start.TotalSeconds,
                                    segment.End.TotalSeconds, audioTrack: -2, ct), ct).ConfigureAwait(false);
                                var cutInfo = await ReadInfoAsync(cut, ct).ConfigureAwait(false);
                                source = cut;
                                stop = null;
                                progressSpan = cutInfo.Duration > TimeSpan.Zero ? cutInfo.Duration : segment.Duration;
                                preAnchor = anchor;
                                prePrefix = Math.Max(0, segment.Start.TotalSeconds - anchor);
                            }
                            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or ArgumentException)
                            {
                                try { File.Delete(cut); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                            }
                        }
                        else if (segment.Start >= TimeSpan.FromSeconds(2))
                        {
                            nonMp4Start = segment.Start;
                            progressSpan = segment.Duration;
                        }
                        string converted = Path.Combine(work, index.ToString(CultureInfo.InvariantCulture) + ".mp4");
                        lock (files) files.Add(converted);
                        await NormalizeWithVlcAsync(source, converted, nonMp4Start, stop, progressSpan, srcInfos[index].Fps, threadsPerJob,
                            new Progress<double>(p => ReportSegment(index, p)), ct).ConfigureAwait(false);
                        if (prePrefix is not null)
                            try { File.Delete(source); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        var result = await ReadInfoAsync(converted, ct).ConfigureAwait(false);
                        double leadingGap = prePrefix is not null && preAnchor > segment.Start.TotalSeconds + 0.005
                            ? Math.Min(segment.Duration.TotalSeconds, preAnchor - segment.Start.TotalSeconds) : 0;
                        TimeSpan expected = prePrefix is not null
                            ? TimeSpan.FromSeconds(Math.Max(0, segment.Duration.TotalSeconds - leadingGap))
                            : nonMp4Start is not null ? segment.Duration : segment.End;
                        if (result.Duration + TimeSpan.FromMilliseconds(100) < expected)
                            throw new InvalidDataException($"Не удалось подготовить видео для монтажа: длительность {result.Duration.TotalSeconds:F3} из {expected.TotalSeconds:F3} с.");
                        TimeSpan start, end = segment.End;
                        if (prePrefix is double prefix)
                        {
                            // Если VLC при transcode проигнорировал elst, видео начинается с ключевого кадра anchor,
                            // а в хвосте могут быть лишние B-кадры: берём точный сдвиг от anchor, не от result.Duration.
                            double withElst = Math.Max(0.05, segment.Duration.TotalSeconds - leadingGap);
                            double withoutElst = withElst + prefix;
                            bool ignoredElst = prefix > 0.05 &&
                                Math.Abs(result.Duration.TotalSeconds - withoutElst) < Math.Abs(result.Duration.TotalSeconds - withElst);
                            start = ignoredElst ? TimeSpan.FromSeconds(prefix) : TimeSpan.Zero;
                            end = TimeSpan.FromSeconds(Math.Min(result.Duration.TotalSeconds, start.TotalSeconds + withElst));
                        }
                        else if (nonMp4Start is not null)
                        {
                            start = TimeSpan.Zero;
                            end = TimeSpan.FromSeconds(Math.Min(result.Duration.TotalSeconds, segment.Duration.TotalSeconds));
                        }
                        else
                        {
                            end = TimeSpan.FromSeconds(Math.Min(result.Duration.TotalSeconds, segment.End.TotalSeconds));
                            start = TimeSpan.FromSeconds(Math.Min(segment.Start.TotalSeconds, Math.Max(0, end.TotalSeconds - 0.05)));
                        }
                        parts[index] = segment with { Path = converted, Start = start, End = end, Gap = segment.Gap + TimeSpan.FromSeconds(leadingGap) };
                        ReportSegment(index, 1);
                    }
                    finally { gate.Release(); }
                }, ct);
            }
            await Task.WhenAll(normalizeTasks).ConfigureAwait(false);
            try
            {
                await RenderWindowsAsync(parts, temp, targetMegabytes,
                    new Progress<double>(p => progress?.Report(0.5 + p * 0.5)), ct, audioSegments: segments, bitrateScale: bitrateScale);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or WindowsTranscodeException)
            {
                ct.ThrowIfCancellationRequested();
                Logging.Log.Warn("Editor", $"Windows не смогла открыть исходный звук ({ex.Message}); извлекаю дорожки через VLC");
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                var trackCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in segments.Select(s => s.Path).Concat(segments.SelectMany(s => s.AudioEvents).Select(e => e.SourcePath).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
                    trackCounts[path] = (await ReadInfoAsync(path, ct)).AudioTracks;
                var sounds = AssemblyAudio.Sounds(segments, path => trackCounts[path]).Where(s => !s.Removed && s.Gain > 0).ToArray();
                var audioCache = new Dictionary<(string Path, int Track), (string File, TimeSpan Duration, double EmptyOffset)>();
                var keys = sounds.Select(s => (Path: Path.GetFullPath(s.Path), s.Track)).Distinct().ToArray();
                for (int k = 0; k < keys.Length; k++)
                {
                    var key = keys[k];
                    string audioFile = Path.Combine(work, $"audio-{k}.m4a");
                    files.Add(audioFile);
                    var audioDuration = await NormalizeAudioWithVlcAsync(key.Path, audioFile, key.Track, ct);
                    double emptyOffset = 0;
                    if (string.Equals(Path.GetExtension(key.Path), ".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        var aTiming = Mp4Trim.ReadTrackTimings(key.Path).Where(t => t.Audio).ElementAtOrDefault(key.Track);
                        if (aTiming is not null && VideoSyncTiming.ShouldApplyEmptyEdit(audioDuration.TotalSeconds, aTiming.EmptySeconds, aTiming.MediaDurationSeconds))
                            emptyOffset = aTiming.EmptySeconds;
                    }
                    audioCache[key] = (audioFile, audioDuration, emptyOffset);
                }
                var normalizedAudio = parts.Select((p, idx) =>
                {
                    var events = sounds.Where(s => s.Owner == idx).Select(s =>
                    {
                        var cached = audioCache[(Path.GetFullPath(s.Path), s.Track)];
                        var trim = VideoSyncTiming.MapAudioWindow(s.Start, s.End, s.Position, cached.Duration, cached.EmptyOffset);
                        return trim is null ? null : new AudioEvent(0, trim.Value.TrimFromStart, cached.Duration - trim.Value.TrimFromEnd, s.Gain)
                        { SourcePath = cached.File, Position = trim.Value.Delay };
                    }).OfType<AudioEvent>().ToArray();
                    return p with { AudioTrack = -1, AudioLinked = false, AudioDetached = true, AudioEvents = events };
                }).ToArray();
                await RenderWindowsAsync(parts, temp, targetMegabytes,
                    new Progress<double>(p => progress?.Report(0.5 + p * 0.5)), ct, audioSegments: normalizedAudio, bitrateScale: bitrateScale);
            }
        }
        finally
        {
            foreach (string file in files)
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { Directory.Delete(work); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static Task NormalizeWithVlcAsync(string input, string output, TimeSpan? startTime, TimeSpan? stopTime, TimeSpan progressSpan,
        double targetFps, int threads, IProgress<double>? progress, CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        var vlc = TranscodeEngine.Value;
        using var media = new Media(vlc, new Uri(input));
        // shortcut: VLC 3 seek breaks MP4 muxing; normalize each input prefix,
        // replace with seek-safe transcoding if long source videos make this too slow.
        string fpsStr = VideoSyncTiming.FormatVlcFps(targetFps);
        media.AddOption(":avcodec-hw=none");
        media.AddOption(":avcodec-threads=0");
        media.AddOption(":no-sout-audio");
        media.AddOption($":sout-transcode-fps={fpsStr}");
        if (startTime is TimeSpan start)
            media.AddOption(":start-time=" + start.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        if (stopTime is TimeSpan stop)
            media.AddOption(":stop-time=" + stop.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        // The bundled VLC has MPEG-4 Part 2, but no 8-bit x264 encoder. Windows can
        // decode this intermediate even without the optional HEVC extension.
        // Явно фиксируем fps внутри transcode и через :sout-transcode-fps, чтобы VFR-исходники
        // (включая AV1 при пережатии без расширений Windows) пересчитывались в ровный CFR.
        media.AddOption($":sout=#transcode{{vcodec=mp4v,fps={fpsStr},venc=avcodec{{codec=mpeg4,qmin=2,qmax=4}},vb=35000,threads={threads}}}:std{{access=file,mux=mp4,dst=" + ChainValue(output) + "}");
        using var player = new MediaPlayer(vlc);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.EndReached += (_, _) => completed.TrySetResult();
        player.EncounteredError += (_, _) => completed.TrySetException(new InvalidOperationException("Не удалось прочитать видео встроенными кодеками."));
        double totalMs = Math.Max(1, progressSpan.TotalMilliseconds);
        player.TimeChanged += (_, e) => progress?.Report(Math.Clamp(e.Time / totalMs, 0, 1));
        using var cancellation = ct.Register(() => completed.TrySetCanceled(ct));
        try
        {
            if (!player.Play(media)) throw new InvalidOperationException("Не удалось подготовить видео для монтажа.");
            await completed.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        finally { player.Stop(); }
    }, ct);

    private static Task<TimeSpan> NormalizeAudioWithVlcAsync(string input, string output, int track, CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        var vlc = AudioTranscodeEngine.Value;
        using var media = new Media(vlc, new Uri(input));
        media.AddOption(":no-video");
        media.AddOption(":no-sout-video");
        // По умолчанию VLC 3 отдаёт в sout все дорожки. В этом режиме
        // :audio-track не участвует в выборе и в M4A попадает ещё и микрофон.
        media.AddOption(":no-sout-all");
        media.AddOption(":no-sout-spu");
        media.AddOption($":audio-track={track}");
        media.AddOption(":sout=#transcode{acodec=mp4a,ab=192,channels=2,samplerate=48000}:std{access=file,mux=mp4,dst=" + ChainValue(output) + "}");
        using var player = new MediaPlayer(vlc);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.EndReached += (_, _) => completed.TrySetResult();
        player.EncounteredError += (_, _) => completed.TrySetException(new InvalidOperationException("Не удалось извлечь звук встроенными кодеками."));
        using var cancellation = ct.Register(() => completed.TrySetCanceled(ct));
        try
        {
            if (!player.Play(media)) throw new InvalidOperationException("Не удалось извлечь звук для монтажа.");
            await completed.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        finally { player.Stop(); }
        ct.ThrowIfCancellationRequested();
        // В M4A нет изображения. Берём длительность тем же API, которое
        // затем разместит звуковое событие в MediaComposition.
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(output));
        var audio = await Windows.Media.Editing.BackgroundAudioTrack.CreateFromFileAsync(file);
        if (audio.OriginalDuration <= TimeSpan.Zero) throw new InvalidDataException("Пустая звуковая дорожка VLC.");
        return audio.OriginalDuration;
    }, ct);

    /// <summary>
    /// Значение опции для строки :sout. VLC разбирает её как цепочку (config_ChainCreate)
    /// и раскрывает значения через config_StringUnescape: специальные символы \, " и '
    /// экранируются обратной косой чертой, а само значение заключается в ДВОЙНЫЕ кавычки.
    /// Внутри кавычек } , и : — обычные символы, поэтому путь с такими знаками не ломает
    /// цепочку. Разделители пути Windows заменяются прямыми слэшами.
    /// </summary>
    internal static string ChainValue(string path)
    {
        var value = new StringBuilder(path.Length + 2);
        value.Append('"');
        foreach (char c in path)
        {
            if (c == '\\') value.Append('/');
            else
            {
                if (c is '"' or '\'') value.Append('\\');
                value.Append(c);
            }
        }
        return value.Append('"').ToString();
    }
}
