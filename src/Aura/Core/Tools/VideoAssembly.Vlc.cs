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

    internal static async Task RenderWithVlcAsync(IReadOnlyList<VideoSegment> segments, string temp,
        int? targetMegabytes, IProgress<double>? progress, CancellationToken ct, double bitrateScale = 0.90)
    {
        var sources = await PlanVlcVideoAsync(segments, ct);
        using var files = new RenderFiles(temp, "normalize");
        var parts = await NormalizeVideoAsync(sources, files, progress, ct);
        var renderProgress = progress is null ? null : new VlcProgress(p => progress.Report(0.5 + p * 0.5));
        try
        {
            // Сначала Windows получает исходный звук без дополнительного сжатия.
            await RenderWindowsAsync(parts, temp, targetMegabytes, renderProgress, ct, segments, bitrateScale);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or WindowsTranscodeException)
        {
            ct.ThrowIfCancellationRequested();
            Logging.Log.Warn("Editor", $"Windows не смогла прочитать исходный материал ({ex.Message}), извлекаю звук через VLC");
            DeleteTemporary(temp);
            var audio = await NormalizeSoundsAsync(segments, parts, files, ct);
            await RenderWindowsAsync(parts, temp, targetMegabytes, renderProgress, ct, audio, bitrateScale);
        }
    }

    // Только пересчёт шкалы. Вызов клиентского кода выполняет RenderProgress.
    private sealed class VlcProgress(Action<double> project) : IProgress<double>
    {
        public void Report(double value) => project(value);
    }

    private sealed record VlcSource(VideoSegment Segment, double Fps, bool Compatible);

    private static async Task<VlcSource[]> PlanVlcVideoAsync(IReadOnlyList<VideoSegment> segments, CancellationToken ct)
    {
        // VLC может отбросить elst при нормализации, вернув вырезанные данные.
        // Проверяем все источники до запуска первой задачи транскодирования.
        foreach (var path in SourcePaths(segments))
        {
            ct.ThrowIfCancellationRequested();
            using var input = File.OpenRead(path);
            if (Mp4Keyframes.ReadBox(input, "moov", ct) is { } moov) Mp4Keyframes.RequireSimpleEdits(moov);
        }
        var result = new VlcSource[segments.Count];
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var info = await ReadInfoAsync(segment.Path, ct);
            bool compatible = Path.GetExtension(segment.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                info.VideoCodec?.ToLowerInvariant() is "h264" or "avc1" or "avc3" or "mp4v";
            result[i] = new(segment, info.Fps, compatible);
        }
        return result;
    }

    private static async Task<VideoSegment[]> NormalizeVideoAsync(VlcSource[] sources, RenderFiles files,
        IProgress<double>? progress, CancellationToken ct)
    {
        // При смешанных кодеках сохраняем уже совместимые части. Если Windows
        // отказала на полностью совместимом наборе, пересобираем все фрагменты.
        int incompatible = sources.Count(s => !s.Compatible);
        int jobs = incompatible > 0 ? incompatible : sources.Length;
        int workers = jobs > 1 ? Math.Clamp(Environment.ProcessorCount / 4, 1, 2) : 1;
        int threads = Math.Clamp(Environment.ProcessorCount / workers, 2, 8);
        var parts = new VideoSegment[sources.Length];
        var fractions = new double[sources.Length];
        double sum = 0;
        await using var updates = RenderProgress.Create(progress);
        void Report(int index, double fraction)
        {
            if (updates is null) return;
            lock (fractions)
            {
                if (fraction <= fractions[index]) return;
                sum += fraction - fractions[index];
                fractions[index] = fraction;
                updates.Report(Math.Min(1, sum / fractions.Length) * 0.5);
            }
        }

        // При ошибке одного фрагмента останавливаем соседние задачи и дожидаемся
        // их выхода до освобождения файлов рабочего каталога.
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workers };
        await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length), options, async (i, token) =>
        {
            var source = sources[i];
            parts[i] = incompatible > 0 && source.Compatible
                ? source.Segment
                : await NormalizeSegmentAsync(source, files, threads, new VlcProgress(p => Report(i, p)), token);
            Report(i, 1);
        });
        return parts;
    }

    // Seek/Stop заданы на шкале исходника VLC. Start/End — на шкале полученного
    // файла. Отдельная начальная пауза сохраняется на шкале монтажа.
    private sealed record VlcWindow(string? Cut, TimeSpan? Seek, TimeSpan? Stop, TimeSpan ProgressSpan,
        TimeSpan Start, TimeSpan End, TimeSpan LeadingGap);

    private static async Task<VlcWindow> PrepareVlcWindowAsync(VideoSegment segment, RenderFiles files, CancellationToken ct)
    {
        if (Path.GetExtension(segment.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            string cut = files.Reserve("cut", "part.mp4");
            try
            {
                // VLC 3 может повредить временные метки MP4 при перемотке. Для
                // длинных записей передаём ему короткую копию с ключевого кадра.
                double anchor = Mp4Trim.CutWithAnchor(segment.Path, cut, segment.Start.TotalSeconds,
                    segment.End.TotalSeconds, audioTrack: -2, ct);
                var info = await ReadInfoAsync(cut, ct);
                var prefix = TimeSpan.FromSeconds(Math.Max(0, segment.Start.TotalSeconds - anchor));
                double delay = anchor - segment.Start.TotalSeconds;
                var gap = delay > 0.005 ? TimeSpan.FromSeconds(Math.Min(segment.Duration.TotalSeconds, delay)) : TimeSpan.Zero;
                return new(cut, null, null, info.Duration, prefix, prefix + segment.Duration - gap, gap);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or ArgumentException)
            {
                Logging.Log.Info("Editor", $"Не удалось подготовить копию с ключевого кадра, читаю исходник: {ex.Message}");
                DeleteTemporary(cut);
            }
        }
        else if (segment.Start >= TimeSpan.FromSeconds(2))
            return new(null, segment.Start, segment.End, segment.Duration, TimeSpan.Zero, segment.Duration, TimeSpan.Zero);
        return new(null, null, segment.End, segment.End, segment.Start, segment.End, TimeSpan.Zero);
    }

    private static async Task<VideoSegment> NormalizeSegmentAsync(VlcSource source, RenderFiles files, int threads,
        IProgress<double> progress, CancellationToken ct)
    {
        var segment = source.Segment;
        var input = await PrepareVlcWindowAsync(segment, files, ct);
        string output = files.Reserve("video", "part.mp4");
        try
        {
            await NormalizeWithVlcAsync(source, input, output, threads, progress, ct);
        }
        finally
        {
            if (input.Cut is not null) DeleteTemporary(input.Cut);
        }
        var result = await ReadInfoAsync(output, ct);
        TimeSpan end = result.Duration < input.End ? result.Duration : input.End;
        if (end <= input.Start || result.Duration + TimeSpan.FromMilliseconds(100) < input.End)
            throw new InvalidDataException($"Не удалось подготовить видео для монтажа: длительность {result.Duration.TotalSeconds:F3} из {input.End.TotalSeconds:F3} с.");
        return segment with { Path = output, Start = input.Start, End = end, Gap = segment.Gap + input.LeadingGap };
    }

    private sealed record VlcAudio(string File, TimeSpan Duration, double EmptyOffset)
    {
        public AudioEvent? Map(AssemblySound sound)
        {
            var trim = VideoSyncTiming.MapAudioWindow(sound.Start, sound.End, sound.Position, Duration, EmptyOffset);
            return trim is null ? null : new AudioEvent(0, trim.Value.TrimFromStart, Duration - trim.Value.TrimFromEnd, sound.Gain)
            { SourcePath = File, Position = trim.Value.Delay };
        }
    }

    private static async Task<VideoSegment[]> NormalizeSoundsAsync(IReadOnlyList<VideoSegment> segments,
        IReadOnlyList<VideoSegment> parts, RenderFiles files, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in SourcePaths(segments))
            counts[path] = (await ReadInfoAsync(path, ct)).AudioTracks;
        var sounds = ResolveSounds(segments, p => counts[p]).Where(s => !s.Removed && s.Gain > 0).ToArray();
        var cache = new Dictionary<(string Path, int Track), VlcAudio>();
        var events = parts.Select(_ => new List<AudioEvent>()).ToArray();
        foreach (var sound in sounds)
        {
            ct.ThrowIfCancellationRequested();
            var key = (Path: Path.GetFullPath(sound.Path), sound.Track);
            if (!cache.TryGetValue(key, out var track))
            {
                string output = files.Reserve("audio", "m4a");
                var duration = await NormalizeAudioWithVlcAsync(key.Path, output, key.Track, ct);
                double delay = 0;
                if (Path.GetExtension(key.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                {
                    var timing = Mp4Trim.InspectTimings(key.Path, ct).Where(t => t.Audio).ElementAtOrDefault(key.Track);
                    if (timing is not null && VideoSyncTiming.ShouldApplyEmptyEdit(
                            duration.TotalSeconds, timing.EmptySeconds, timing.MediaDurationSeconds))
                        delay = timing.EmptySeconds;
                }
                cache[key] = track = new(output, duration, delay);
            }
            if (track.Map(sound) is { } mapped) events[sound.Owner].Add(mapped);
        }
        return parts.Select((p, i) => p with
        {
            AudioTrack = -1, AudioLinked = false, AudioDetached = true, AudioEvents = events[i].ToArray()
        }).ToArray();
    }

    private static async Task RunVlcAsync(LibVLC vlc, Media media, string failure, CancellationToken ct,
        IProgress<double>? progress = null, TimeSpan span = default)
    {
        ct.ThrowIfCancellationRequested();
        using var player = new MediaPlayer(vlc);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.EndReached += (_, _) => completed.TrySetResult();
        player.EncounteredError += (_, _) => completed.TrySetException(new InvalidOperationException(failure));
        if (progress is not null)
        {
            double totalMs = Math.Max(1, span.TotalMilliseconds);
            player.TimeChanged += (_, e) => progress.Report(Math.Clamp(e.Time / totalMs, 0, 1));
        }
        using var cancellation = ct.Register(() => completed.TrySetCanceled(ct));
        bool finished = false;
        try
        {
            if (!player.Play(media)) throw new InvalidOperationException(failure);
            await completed.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            finished = true;
        }
        finally
        {
            // Stop завершает запись контейнера. После успешного EndReached ошибку
            // Stop передаём вызывающему. При отмене сохраняем исходную причину.
            try { player.Stop(); }
            catch (Exception ex) when (!finished)
            {
                Logging.Log.Warn("Editor", "Завершение преобразования VLC: " + ex.Message);
            }
        }
    }

    private static async Task NormalizeWithVlcAsync(VlcSource source, VlcWindow window, string output,
        int threads, IProgress<double> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var vlc = TranscodeEngine.Value;
        using var media = new Media(vlc, new Uri(Path.GetFullPath(window.Cut ?? source.Segment.Path)));
        string fpsStr = VideoSyncTiming.FormatVlcFps(source.Fps);
        media.AddOption(":avcodec-hw=none");
        media.AddOption(":avcodec-threads=0");
        media.AddOption(":no-sout-audio");
        media.AddOption($":sout-transcode-fps={fpsStr}");
        if (window.Seek is TimeSpan start)
            media.AddOption(":start-time=" + start.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        if (window.Stop is TimeSpan stop)
            media.AddOption(":stop-time=" + stop.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture));
        // The bundled VLC has MPEG-4 Part 2, but no 8-bit x264 encoder. Windows can
        // decode this intermediate even without the optional HEVC extension.
        // Явно фиксируем fps внутри transcode и через :sout-transcode-fps, чтобы VFR-исходники
        // (включая AV1 при пережатии без расширений Windows) пересчитывались в ровный CFR.
        media.AddOption($":sout=#transcode{{vcodec=mp4v,fps={fpsStr},venc=avcodec{{codec=mpeg4,qmin=2,qmax=4}},vb=35000,threads={threads}}}:std{{access=file,mux=mp4,dst=" + ChainValue(output) + "}");
        await RunVlcAsync(vlc, media, "Не удалось подготовить видео для монтажа.", ct, progress, window.ProgressSpan);
    }

    internal static Task<TimeSpan> NormalizeAudioWithVlcAsync(string input, string output, int track, CancellationToken ct) => Task.Run(async () =>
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
        await RunVlcAsync(vlc, media, "Не удалось извлечь звук для монтажа.", ct);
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
