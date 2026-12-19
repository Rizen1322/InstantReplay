using System.Globalization;

namespace Aura.Core.Tools;

/// <summary>
/// Чистая математика и построение фильтров синхронизации звука и видео для всех
/// трёх конвейеров рендера (FFmpeg, Windows MediaComposition, VLC).
/// </summary>
internal static class VideoSyncTiming
{
    // 5 мс lookahead при 48 кГц сдвигают пики на 239 отсчётов. Компенсируем
    // задержку и дочитываем хвост до обрезки по длительности проекта.
    internal const string MixLimiter = "alimiter=limit=0.97:attack=5:release=50:level=disabled:latency=1";

    public readonly record struct WindowsAudioTrim(TimeSpan TrimFromStart, TimeSpan TrimFromEnd, TimeSpan Delay);
    public readonly record struct WindowsVideoTrim(TimeSpan LeadingBlack, TimeSpan TrimFromStart, TimeSpan TrimFromEnd);

    /// <summary>
    /// Понять по фактической длительности объекта Windows (<see cref="Windows.Media.Editing.MediaClip"/>
    /// или <see cref="Windows.Media.Editing.BackgroundAudioTrack"/>), проигнорировала ли
    /// Windows пустой отрезок <c>elst</c> перед дорожкой: если длительность близка к
    /// «голой» медиадорожке без <paramref name="emptySeconds"/>, сдвиг нужно добавить вручную.
    /// </summary>
    public static bool ShouldApplyEmptyEdit(double reportedDurationSeconds, double emptySeconds, double mediaDurationSeconds)
    {
        if (emptySeconds <= 0.005) return false;
        return Math.Abs(reportedDurationSeconds - mediaDurationSeconds)
             < Math.Abs(reportedDurationSeconds - (emptySeconds + mediaDurationSeconds));
    }

    /// <summary>
    /// Перевести окно звука [<paramref name="soundStart"/>, <paramref name="soundEnd"/>) на шкале
    /// фильма в параметры <c>BackgroundAudioTrack</c>, когда дорожка в медиа начинается с
    /// отступом <paramref name="trackOffsetSeconds"/> (пустой отрезок <c>elst</c>).
    /// </summary>
    public static WindowsAudioTrim? MapAudioWindow(
        TimeSpan soundStart,
        TimeSpan soundEnd,
        TimeSpan soundPosition,
        TimeSpan trackOriginalDuration,
        double trackOffsetSeconds)
    {
        double localStart = soundStart.TotalSeconds - trackOffsetSeconds;
        double localEnd = soundEnd.TotalSeconds - trackOffsetSeconds;
        if (localEnd <= 0) return null;

        TimeSpan delay = soundPosition;
        TimeSpan trimStart;
        if (localStart < 0)
        {
            delay += TimeSpan.FromSeconds(-localStart);
            trimStart = TimeSpan.Zero;
        }
        else
        {
            trimStart = TimeSpan.FromSeconds(localStart);
        }

        TimeSpan endPos = TimeSpan.FromSeconds(Math.Min(trackOriginalDuration.TotalSeconds, localEnd));
        if (trimStart >= endPos) return null;
        return new WindowsAudioTrim(trimStart, trackOriginalDuration - endPos, delay);
    }

    /// <summary>
    /// То же для видеодорожки с пустым отрезком <c>elst</c>: часть до
    /// <paramref name="videoEmptySeconds"/> превращается в чёрный заполнитель.
    /// </summary>
    public static WindowsVideoTrim? MapVideoWindow(
        TimeSpan segmentStart,
        TimeSpan segmentEnd,
        TimeSpan clipOriginalDuration,
        double videoEmptySeconds)
    {
        double localStart = segmentStart.TotalSeconds - videoEmptySeconds;
        double localEnd = segmentEnd.TotalSeconds - videoEmptySeconds;
        if (localEnd <= 0) return null;

        TimeSpan leadingBlack = TimeSpan.Zero;
        TimeSpan trimStart;
        if (localStart < 0)
        {
            leadingBlack = TimeSpan.FromSeconds(-localStart);
            trimStart = TimeSpan.Zero;
        }
        else
        {
            trimStart = TimeSpan.FromSeconds(localStart);
        }

        TimeSpan endPos = TimeSpan.FromSeconds(Math.Min(clipOriginalDuration.TotalSeconds, localEnd));
        if (trimStart >= endPos) return null;
        return new WindowsVideoTrim(leadingBlack, trimStart, clipOriginalDuration - endPos);
    }

    public static string BuildFfmpegSameInputAudioFilter(int inputIndex, int trackIndex, double relStartSeconds, double relEndSeconds)
    {
        string start = Num(Math.Max(0, relStartSeconds));
        string end = Num(Math.Max(0, relEndSeconds));
        // Не используем asetpts=PTS-STARTPTS: он сбрасывает стартовый сдвиг elst
        // и сдвигает звук к началу видео. При relStart > 0 вычитаем только сам сдвиг обрезки.
        string shift = relStartSeconds > 0 ? $",asetpts=PTS-{start}/TB" : "";
        return $"[{inputIndex}:a:{trackIndex}]atrim=start={start}:end={end}{shift}";
    }

    public static string BuildFfmpegExtraAudioFilter(int inputIndex, int trackIndex, double durationSeconds) =>
        $"[{inputIndex}:a:{trackIndex}]atrim=start=0:end={Num(Math.Max(0, durationSeconds))}";

    public static string BuildFfmpegAudioPostFilter(double gain, double positionMs)
    {
        string delay = positionMs > 0.001 ? $",adelay={Num(positionMs)}:all=1" : "";
        return $"volume={Num(gain)},aresample=48000:async=1:first_pts=0,aformat=channel_layouts=stereo{delay}";
    }

    public static string BuildFfmpegVideoFilter(int inputIndex, string resizePrefix, string rate) =>
        $"[{inputIndex}:v:0]{resizePrefix}setsar=1,format=yuv420p,fps={rate}:start_time=0";

    public static string FormatVlcFps(double fps)
    {
        double clamped = double.IsFinite(fps) && fps > 0 ? Math.Clamp(fps, 1, 120) : 30;
        return clamped.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string Num(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
