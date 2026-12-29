using Aura.Core.Settings;
using System.Diagnostics;
using Aura.Core.Storage;
using LibVLCSharp.Shared;
using Aura.Core.Audio;
using Aura.Core.Saving.Mp4;

namespace Aura.Core.Tools;

/// <summary>В ffmpeg нет декодера для кодека исходника (например, AV1 в минимальной сборке).</summary>
public sealed class FfmpegDecoderMissingException(string message) : InvalidOperationException(message);

/// <summary>Windows (Media Foundation) не смогла перекодировать ролик.</summary>
public sealed class WindowsTranscodeException(string message) : InvalidOperationException(message);

public static partial class VideoAssembly
{
    // ReadInfoAsync вызывается на каждый файл и каждую проверку границ, а создание
    // LibVLC заново грузит нативные модули и кодеки — это дорого. Поэтому один общий
    // движок на процесс, потокобезопасно создаётся Lazy. Не освобождаем его вообще:
    // Media.Parse завершается в потоке колбэка VLC, и освобождение движка оттуда
    // зависает (движок ждёт тот же колбэк). Media по-прежнему создаётся на вызов.
    private static readonly Lazy<LibVLC> InfoEngine = new(() =>
    {
        LibVLCSharp.Shared.Core.Initialize();
        return new LibVLC("--quiet", "--no-video-title-show");
    });

    private static readonly VideoInfoCache InfoCache = new(256);

    public static Task<VideoFileInfo> ReadInfoAsync(string path, CancellationToken ct = default) => Task.Run(async () =>
    {
        string full = Path.GetFullPath(path);
        var fi = new FileInfo(full);
        if (!fi.Exists) throw new FileNotFoundException(Loc.Text("Видеофайл не найден.", "Video file not found."), path);
        if (InfoCache.Get(full, fi.Length, fi.LastWriteTimeUtc) is { } cached) return cached;
        using var media = new Media(InfoEngine.Value, new Uri(full));
        using var cancel = ct.Register(media.ParseStop);
        await media.Parse(MediaParseOptions.ParseLocal, timeout: 15000, cancellationToken: ct);
        // Parse может завершиться в потоке колбэка VLC: продолжение уводим в пул потоков,
        // чтобы не работать с Media в чужом колбэке.
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        var videos = media.Tracks.Where(t => t.TrackType == TrackType.Video).ToArray();
        if (videos.Length == 0 || media.Duration <= 0) throw new InvalidDataException(Loc.Text("В файле нет доступного видео или не определена длительность.", "No playable video or duration unavailable."));
        var video = videos[0].Data.Video;
        double fps = video.FrameRateDen > 0 ? (double)video.FrameRateNum / video.FrameRateDen : 30;
        bool anamorphic = video.SarDen > 0 && video.SarNum > 0 && video.SarNum != video.SarDen;
        int width = checked((int)Math.Round(video.Width * (video.SarDen > 0 ? (double)video.SarNum / video.SarDen : 1)));
        int height = (int)video.Height;
        if (video.Orientation is VideoOrientation.LeftTop or VideoOrientation.LeftBottom or VideoOrientation.RightTop or VideoOrientation.RightBottom)
            (width, height) = (height, width);
        var info = new VideoFileInfo(TimeSpan.FromMilliseconds(media.Duration), width, height,
            double.IsFinite(fps) && fps > 0 ? Math.Min(fps, 240) : 30, media.Tracks.Count(t => t.TrackType == TrackType.Audio), video.Orientation != VideoOrientation.TopLeft)
        { VideoCodec = FourCC(videos[0].Codec), Anamorphic = anamorphic };
        InfoCache.Store(full, fi.Length, fi.LastWriteTimeUtc, info);
        return info;
    }, ct);

    private static string? FourCC(uint codec)
    {
        if (codec == 0) return null;
        Span<char> chars = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            char c = (char)((codec >> (8 * i)) & 0xFF);
            chars[i] = c is >= ' ' and <= '~' ? c : ' ';
        }
        string value = new string(chars).Trim();
        return value.Length == 0 ? null : value;
    }

    public static async Task<string> RenderAsync(IReadOnlyList<VideoSegment> segments, string output,
        string? ffmpeg = null, int? targetMegabytes = null, IProgress<double>? progress = null,
        CancellationToken ct = default, bool forceRender = false, bool copyOnly = false)
    {
        if (segments.Count == 0) throw new ArgumentException(Loc.Text("Добавьте хотя бы один фрагмент.", "Add at least one segment."));
        foreach (var segment in segments) segment.Validate();
        output = System.IO.Path.GetFullPath(output);
        if (segments.Any(s => string.Equals(System.IO.Path.GetFullPath(s.Path), output, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Loc.Text("Выберите новое имя: исходные видео нельзя перезаписывать.", "Choose a new name to avoid overwriting the original videos."));
        if (File.Exists(output)) throw new IOException(Loc.Text("Файл уже существует. Выберите новое имя.", "File already exists. Choose a new name."));
        if (targetMegabytes is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(targetMegabytes));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(output)!);
        string temp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(output)!, $".aura-assembly-{Guid.NewGuid():N}.part.mp4");
        try
        {
            bool tryRemux = !forceRender && segments.Count == 1;
            if (tryRemux && targetMegabytes is int estLimit)
            {
                var info = await ReadInfoAsync(segments[0].Path, ct);
                double totalSec = Math.Max(0.1, info.Duration.TotalSeconds);
                double estimatedBytes = new FileInfo(segments[0].Path).Length * (segments[0].Duration.TotalSeconds / totalSec);
                tryRemux = estimatedBytes <= estLimit * 1024.0 * 1024.0 * 1.15;
            }
            bool copied = tryRemux && await TryRemuxAsync(segments[0], temp, progress, ct, copyOnly);
            if (copied && targetMegabytes is int remuxLimit && new FileInfo(temp).Length > remuxLimit * 1024L * 1024L)
            {
                DeleteTemporary(temp);
                copied = false;
            }
            if (!forceRender && !copied && segments.Count > 1 && await CanTryFastConcatAsync(segments, targetMegabytes, ct))
            {
                copied = await TryConcatAsync(segments, temp, progress, ct, copyOnly);
                if (copied && targetMegabytes is int concatLimit && new FileInfo(temp).Length > concatLimit * 1024L * 1024L)
                {
                    DeleteTemporary(temp);
                    copied = false;
                }
            }
            if (!copied && copyOnly)
                throw new NotSupportedException(Loc.Text("Эти отрезки нельзя скопировать без потерь. Выберите «Авто» или «Точный».", "These segments cannot be copied losslessly. Choose Auto or Precise."));
            if (!copied && ffmpeg is not null && await UndecodableCodecAsync(segments, ffmpeg, ct) is string codec)
            {
                // Минимальный ffmpeg не умеет, например, AV1 (запись Aura на RTX 40):
                // такие исходники монтирует Windows или VLC, а не ffmpeg.
                Logging.Log.Info("Editor", $"ffmpeg не декодирует {codec}; монтаж через Windows");
                ffmpeg = null;
            }
            async Task TranscodeAsync(double bitrateScale)
            {
                if (ffmpeg is not null)
                {
                    try
                    {
                        await RenderFfmpegAsync(segments, temp, ffmpeg, targetMegabytes, progress, ct, bitrateScale: bitrateScale);
                        return;
                    }
                    catch (Exception ex) when (ex is FfmpegDecoderMissingException or H264UnavailableException)
                    {
                        ct.ThrowIfCancellationRequested();
                        Logging.Log.Info("Editor", "Резервное кодирование H.264 через Windows: " + ex.Message);
                        File.Delete(temp);
                    }
                }
                try { await Task.Run(() => RenderWindowsAsync(segments, temp, targetMegabytes, progress, ct, bitrateScale: bitrateScale), ct); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or WindowsTranscodeException)
                {
                    ct.ThrowIfCancellationRequested();
                    Logging.Log.Warn("Editor", $"Windows не смогла выполнить монтаж (0x{ex.HResult:X8}: {ex.Message}), подготовка источников через VLC");
                    File.Delete(temp);
                    await Task.Run(() => RenderWithVlcAsync(segments, temp, targetMegabytes, progress, ct, bitrateScale), ct);
                }
            }
            if (!copied) await TranscodeAsync(0.90);
            ct.ThrowIfCancellationRequested();
            long size = new FileInfo(temp).Length;
            if (size == 0) throw new InvalidDataException(Loc.Text("Не удалось записать видео.", "Could not write video."));
            if (targetMegabytes is int limit && size > limit * 1024L * 1024L)
            {
                double retryScale = Math.Clamp(0.90 * (limit * 1024.0 * 1024.0) / size * 0.96, 0.20, 0.88);
                Logging.Log.Info("Editor", $"Размер {size / (1024.0 * 1024.0):F2} МБ превысил лимит {limit} МБ; повтор с коэффициентом {retryScale:F2}");
                DeleteTemporary(temp);
                await TranscodeAsync(retryScale);
                ct.ThrowIfCancellationRequested();
                size = new FileInfo(temp).Length;
                if (size == 0) throw new InvalidDataException(Loc.Text("Не удалось записать видео.", "Could not write video."));
                if (size > limit * 1024L * 1024L)
                    throw new InvalidOperationException(Loc.Text("Видео получилось больше выбранного лимита. Уменьшите длительность или увеличьте лимит.", "Video exceeds the selected size limit. Shorten it or increase the limit."));
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, output);
            RenderProgress.ReportSafely(progress, 1);
            return output;
        }
        finally { DeleteTemporary(temp); }
    }

    private static async Task<bool> CanTryFastConcatAsync(IReadOnlyList<VideoSegment> segments, int? targetMegabytes, CancellationToken ct)
    {
        VideoFileInfo? baseline = null;
        double estimatedBytes = 0;
        foreach (var part in segments)
        {
            if (part.Gap != TimeSpan.Zero || part.AudioDetached || !string.Equals(Path.GetExtension(part.Path), ".mp4", StringComparison.OrdinalIgnoreCase))
                return false;
            var info = await ReadInfoAsync(part.Path, ct);
            baseline ??= info;
            if (info.Width != baseline.Width || info.Height != baseline.Height ||
                !string.Equals(info.VideoCodec, baseline.VideoCodec, StringComparison.OrdinalIgnoreCase))
                return false;
            if (targetMegabytes is not null)
                estimatedBytes += new FileInfo(part.Path).Length * (part.Duration.TotalSeconds / Math.Max(0.1, info.Duration.TotalSeconds));
        }
        return targetMegabytes is not int limit || estimatedBytes <= limit * 1024.0 * 1024.0 * 1.15;
    }

    /// <summary>Первый видеокодек исходников, который этот ffmpeg не декодирует; null — все читаются.</summary>
    private static async Task<string?> UndecodableCodecAsync(IReadOnlyList<VideoSegment> segments, string ffmpeg, CancellationToken ct)
    {
        foreach (string path in segments.Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var info = await ReadInfoAsync(path, ct);
            if (!Ffmpeg.CanDecode(ffmpeg, info.VideoCodec)) return info.VideoCodec;
        }
        return null;
    }

    private static bool IsTrimmed(VideoSegment part, VideoFileInfo info) =>
        part.Start > TimeSpan.Zero || part.End < info.Duration;

    /// <summary>Копирование видео целиком либо явно выбранная вырезка по списку правок.</summary>
    private static async Task<bool> TryRemuxAsync(VideoSegment part, string output, IProgress<double>? progress,
        CancellationToken ct, bool copyOnly)
    {
        if (!CanCopyMp4(part)) return false;
        var info = await ReadInfoAsync(part.Path, ct);
        // Данные до выбранной границы могут остаться в MP4 даже при правильном
        // воспроизведении elst. Копируем такие фрагменты только по явному запросу.
        if (!copyOnly && IsTrimmed(part, info)) return false;
        if (part.End > info.Duration + TimeSpan.FromMilliseconds(20)) return false;
        var sounds = ResolveSounds([part], _ => info.AudioTracks).Where(s => !s.Removed).ToArray();
        if (sounds.Any(s => s.Finish > part.Duration + TimeSpan.FromMilliseconds(10))) return false;
        var audible = sounds.Where(s => s.Gain > 0).ToArray();
        if (audible.Any(s => s.Detached)) return false;
        var tracks = audible.Select(s => s.Track).Distinct().OrderBy(t => t).ToArray();
        int audioTrack = tracks.Length switch { 0 => -2, 1 => tracks[0], _ => -1 };
        bool directCopy = tracks.Length == 0 ||
            tracks.Length == 1 && audible.Length == 1 && Math.Abs(audible[0].Gain - 1) < 1e-4 &&
            audible[0].Start == part.Start && audible[0].End == part.End;
        Mp4Trim.AudioMixer? mix = directCopy ? null : MixForSelection(part, ct);

        var clock = Stopwatch.StartNew();
        try
        {
            await Task.Run(() => Mp4Trim.CutForExport(part.Path, output, part.Start.TotalSeconds, part.End.TotalSeconds,
                audioTrack, value => RenderProgress.ReportSafely(progress, value), ct, mix, allowHidden: copyOnly), ct);
            Logging.Log.Info("Editor", $"Экспорт фрагмента без перекодирования видео: {clock.ElapsedMilliseconds} мс, " +
                $"звук {(mix is not null ? "сведён в одну дорожку" : audioTrack < 0 ? "без звука" : "дорожка " + (audioTrack + 1))}");
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            File.Delete(output);
            Logging.Log.Info("Editor", "Быстрый экспорт фрагмента недоступен: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Склейка без перекодирования видео. Звук с неполными пакетами на стыках
    /// перекодируется один раз на всю длительность монтажа.
    /// </summary>
    private static async Task<bool> TryConcatAsync(IReadOnlyList<VideoSegment> segments, string output,
        IProgress<double>? progress, CancellationToken ct, bool copyOnly)
    {
        if (segments.Count < 2) return false;
        var infos = new Dictionary<string, VideoFileInfo>(StringComparer.OrdinalIgnoreCase);
        var tracks = new List<int>();
        bool needsMix = false;
        foreach (var part in segments)
        {
            if (!CanCopyMp4(part)) return false;
            if (!infos.TryGetValue(part.Path, out var info)) infos[part.Path] = info = await ReadInfoAsync(part.Path, ct);
            if (!copyOnly && IsTrimmed(part, info)) return false;
            if (part.Start < TimeSpan.Zero || part.End > info.Duration + TimeSpan.FromMilliseconds(20))
                return false;
            var sounds = ResolveSounds([part], _ => info.AudioTracks).Where(s => !s.Removed).ToArray();
            if (sounds.Any(s => s.Finish > part.Duration + TimeSpan.FromMilliseconds(10))) return false;
            var audible = sounds.Where(s => s.Gain > 0).ToArray();
            if (audible.Any(s => s.Detached)) return false;
            var audibleTracks = audible.Select(s => s.Track).Distinct().ToArray();
            bool segmentNeedsMix = audibleTracks.Length > 1 ||
                audible.Any(s => Math.Abs(s.Gain - 1) >= 1e-4 || s.Start != part.Start || s.End != part.End);
            needsMix |= segmentNeedsMix;
            tracks.Add(audibleTracks.Length == 0 ? -2 : audibleTracks.Length == 1 ? audibleTracks[0] : -1);
        }
        if (!needsMix && tracks.Where(t => t >= 0).Distinct().Count() > 1) needsMix = true;

        var tempParts = new List<string>();
        try
        {
            for (int i = 0; i < segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string cut = output + $".cut{i}.mp4";
                tempParts.Add(cut);
                var part = segments[i];
                int index = i;
                int audioTrack = tracks[index];
                Mp4Trim.AudioMixer? mix = audioTrack == -2 || !needsMix ? null : MixForSelection(part, ct);
                await Task.Run(() => Mp4Trim.CutForExport(part.Path, cut, part.Start.TotalSeconds, part.End.TotalSeconds,
                    audioTrack, value => RenderProgress.ReportSafely(progress, (index + value) / segments.Count * 0.7), ct, mix,
                    allowHidden: copyOnly), ct);
            }
            var durations = segments.Select(s => s.Duration.TotalSeconds).ToArray();
            var clock = Stopwatch.StartNew();
            await Task.Run(() => Mp4Trim.Concat(tempParts, durations, output,
                value => RenderProgress.ReportSafely(progress, 0.7 + value * 0.3), ct, parts => AssemblyAac.Join(parts, ct)), ct);
            Logging.Log.Info("Editor", $"Экспорт монтажа без перекодирования видео: {segments.Count} фрагментов, {clock.ElapsedMilliseconds} мс");
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or ArgumentException or
                                      InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            File.Delete(output);
            Logging.Log.Info("Editor", "Быстрая склейка фрагментов недоступна: " + ex.Message);
            return false;
        }
        finally
        {
            foreach (string cut in tempParts)
            {
                DeleteTemporary(cut);
            }
        }
    }

    // Снятый звук без размещённых событий можно исключить из MP4 без перекодирования.
    // Дорожки из другого файла требуют проверки их собственного источника в рендерере.
    private static bool CanCopyMp4(VideoSegment part) =>
        part.Gap == TimeSpan.Zero && (!part.AudioDetached || part.AudioEvents.Count == 0) &&
        string.Equals(Path.GetExtension(part.Path), ".mp4", StringComparison.OrdinalIgnoreCase) &&
        part.AudioEvents.All(e => e.SourcePath is null || string.Equals(e.SourcePath, part.Path, StringComparison.OrdinalIgnoreCase));

    private static Mp4Trim.AudioMixer MixForSelection(VideoSegment part, CancellationToken ct) =>
        clips => AudioMixdown.Mix(clips, ct, (i, sec) => (float)AssemblyAudio.GainAt(part, clips[i].SourceTrackIndex, sec));

    private static IEnumerable<string> SourcePaths(IReadOnlyList<VideoSegment> segments) =>
        segments.Select(s => s.Path)
            .Concat(segments.SelectMany(s => s.AudioEvents).Select(e => e.SourcePath).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<AssemblySound> ResolveSounds(IReadOnlyList<VideoSegment> segments, Func<string, int> trackCount)
    {
        foreach (var part in segments)
        {
            if (part.AudioTrack >= 0) VideoEditor.RequireAudioTrack(part.AudioTrack, trackCount(part.Path));
            foreach (var audio in part.AudioEvents)
                VideoEditor.RequireAudioTrack(audio.Track, trackCount(audio.SourcePath ?? part.Path));
        }
        return AssemblyAudio.Sounds(segments, trackCount);
    }

    // Временные файлы принадлежат конкретной попытке рендера. Отменённая задача
    // VLC не может удалить файлы следующей попытки или пользовательский результат.
    private sealed class RenderFiles(string output, string stage) : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!,
            $".aura-{stage}-{Guid.NewGuid():N}");
        private readonly List<string> _paths = [];

        public string Reserve(string label, string extension)
        {
            lock (_paths)
            {
                if (_paths.Count == 0) Directory.CreateDirectory(_directory);
                string path = Path.Combine(_directory, $"{label}-{_paths.Count}.{extension}");
                _paths.Add(path);
                return path;
            }
        }

        public void Dispose()
        {
            if (_paths.Count == 0) return;
            foreach (string path in _paths) DeleteTemporary(path);
            try { Directory.Delete(_directory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logging.Log.Warn("Editor", $"Не удалось удалить рабочую папку монтажа {Path.GetFileName(_directory)}: {ex.Message}");
            }
        }
    }

    private static uint TargetBitrate(int megabytes, double seconds, double scale = 0.90)
    {
        double bitrate = megabytes * 1024.0 * 1024 * 8 * scale / seconds - 140000;
        if (bitrate < 100000) throw new InvalidOperationException(Loc.Text("Лимит слишком мал для такой длительности. Увеличьте лимит или сократите ролик.", "Size limit too low for this duration. Raise the limit or shorten the video."));
        return (uint)Math.Min(bitrate, 100_000_000);
    }

    private static (int Width, int Height) OutputSize(int width, int height, uint? bitrate)
    {
        int maxHeight = bitrate switch { < 700000 => 480, < 1500000 => 720, < 4500000 => 1080, < 8000000 => 1440, _ => height };
        double scale = Math.Min(1, (double)maxHeight / Math.Max(1, height));
        return (Math.Max(2, (int)(width * scale) / 2 * 2), Math.Max(2, (int)(height * scale) / 2 * 2));
    }

    internal static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logging.Log.Warn("Editor", $"Не удалось удалить временный файл {Path.GetFileName(path)}: {ex.Message}");
        }
    }
}
