using Aura.Core.Settings;
using Aura.Core.Logging;
using Aura.Core.Storage;
using Windows.Media.Editing;
using Windows.Storage;

namespace Aura.Core.Tools;

/// <summary>
/// Экспорт фрагмента из встроенного редактора.
///
/// Точный режим использует общий монтажный конвейер и встроенные кодеки.
/// Временный файл публикуется только после успешного рендера:
/// оборванный экспорт никогда не появляется в библиотеке как готовый клип.
/// </summary>
public static class VideoEditor
{
    internal static Task PrepareMixedAudioAsync(string input, string output, int tracks, string? ffmpeg, CancellationToken ct) => Task.Run(async () =>
    {
        string part = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, $".aura-mix-{Guid.NewGuid():N}.m4a");
        try
        {
            try
            {
                Saving.Mp4.Mp4Trim.MixAudio(input, part, audio => Audio.AudioMixdown.Mix(audio, ct), ct);
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or IOException or UnauthorizedAccessException) && ffmpeg is not null)
            {
                ct.ThrowIfCancellationRequested();
                Log.Info("Editor", $"Не удалось свести звук штатным кодеком, пробую FFmpeg: {ex.Message}");
                await Ffmpeg.MixAudioAsync(ffmpeg, input, output, tracks, ct);
                return;
            }
            ct.ThrowIfCancellationRequested();
            File.Move(part, output);
        }
        finally { VideoAssembly.DeleteTemporary(part); }
    }, ct);

    internal static uint WindowsAudioTrackIndex(string input, int count, int requested)
    {
        RequireAudioTrack(requested, count);
        if (count == 1) return 0;
        using var file = File.OpenRead(input);
        // Проверено звуком: Windows разворачивает дорожки MP4, но сохраняет порядок MKV.
        bool mp4 = Saving.Mp4.Mp4Keyframes.ReadTopLevel(file, "ftyp") is not null;
        return (uint)(mp4 ? count - 1 - requested : requested);
    }

    internal static void RequireAudioTrack(int index, int count)
    {
        if (index < 0 || index >= count)
            throw new InvalidDataException(Loc.Text("Выбранная звуковая дорожка отсутствует.", "Selected audio track missing."));
    }

    // У прямой обрезки MP4 -1 означает все дорожки, -2 — без звука.
    // На шкале монтажа отсутствие звука задаётся отсоединёнными пустыми событиями.
    private static VideoSegment TrimSegment(string input, TimeSpan start, TimeSpan end, int audioTrackIndex) =>
        audioTrackIndex switch
        {
            < -2 => throw new ArgumentOutOfRangeException(nameof(audioTrackIndex)),
            -2 => new(input, start, end) { AudioDetached = true, AudioLinked = false },
            _ => new(input, start, end, audioTrackIndex)
        };

    public static string CreateOutputPath(string input)
    {
        string desired = Path.ChangeExtension(input, ".mp4");
        return FileNaming.NextAvailablePath(desired, suffix: Loc.Text(" (фрагмент)", " (clip)"));
    }

    public static async Task<TimeSpan> ReadDurationAsync(string input)
    {
        var file = await StorageFile.GetFileFromPathAsync(input);
        var clip = await MediaClip.CreateFromFileAsync(file);
        return clip.OriginalDuration;
    }

    /// <summary>
    /// Вырезать фрагмент своими силами, без перекодирования и без кодеков
    /// (<see cref="Saving.Mp4.Mp4Trim"/>): работает для H.264, HEVC и AV1 на любой
    /// Windows. <paramref name="audioTrackIndex"/> -1 — все дорожки: при
    /// <paramref name="mixAudio"/> они сводятся в одну (звук перекодируется, видео нет),
    /// иначе остаются отдельными.
    /// </summary>
    public static async Task<string> TrimLosslessAsync(
        string input,
        TimeSpan start,
        TimeSpan end,
        int audioTrackIndex = -1,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        bool mixAudio = false)
    {
        ValidateRange(start, end);
        string output = CreateOutputPath(input);
        string tempPath = Path.Combine(
            Path.GetDirectoryName(output)!,
            ".aura-edit-" + Guid.NewGuid().ToString("N") + ".part.mp4");

        Log.Info("Editor", $"Вырезка без перекодирования {Path.GetFileName(input)}: {start} — {end}, " +
                           $"audio={audioTrackIndex}{(mixAudio ? ", сведение" : "")}");
        try
        {
            await Task.Run(() => Saving.Mp4.Mp4Trim.Cut(
                input, tempPath, start.TotalSeconds, end.TotalSeconds, audioTrackIndex,
                p => RenderProgress.ReportSafely(progress, p), ct, mixAudio ? Audio.AudioMixdown.Mix : null), ct);
            if (File.Exists(output)) output = CreateOutputPath(input);
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, output);
            RenderProgress.ReportSafely(progress, 1);
            return output;
        }
        catch
        {
            VideoAssembly.DeleteTemporary(tempPath);
            throw;
        }
    }

    public static Task<string> TrimAutoAsync(string input, TimeSpan start, TimeSpan end,
        int audioTrackIndex = -1, IProgress<double>? progress = null, CancellationToken ct = default, string? ffmpeg = null)
    {
        ValidateRange(start, end);
        return VideoAssembly.RenderAsync([TrimSegment(input, start, end, audioTrackIndex)],
            CreateOutputPath(input), ffmpeg, progress: progress, ct: ct);
    }

    public static async Task<string> TrimPreciseAsync(
        string input,
        TimeSpan start,
        TimeSpan end,
        int audioTrackIndex = -1,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        string? ffmpeg = null)
    {
        ValidateRange(start, end);
        var info = await VideoAssembly.ReadInfoAsync(input, ct);
        if (end > info.Duration) end = info.Duration;
        ValidateRange(start, end);
        if (audioTrackIndex >= 0) RequireAudioTrack(audioTrackIndex, info.AudioTracks);
        Log.Info("Editor", $"Точный экспорт {Path.GetFileName(input)}: {start} — {end}");
        return await VideoAssembly.RenderAsync([TrimSegment(input, start, end, audioTrackIndex)],
            CreateOutputPath(input), ffmpeg, progress: progress, ct: ct, forceRender: true);
    }

    internal static void ValidateRange(TimeSpan start, TimeSpan end)
    {
        if (start < TimeSpan.Zero || end <= start || end - start < TimeSpan.FromMilliseconds(50))
            throw new ArgumentOutOfRangeException(nameof(end), Loc.Text("фрагмент должен быть длиннее 0,05 секунды", "Segment must exceed 0.05 seconds"));
    }
}
