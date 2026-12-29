using Aura.Core.Settings;

namespace Aura.Core.Buffering;

/// <summary>План на заполненное кольцо и одно сохранение. Видео закрепляется
/// в арене, AAC копируется. На диске хранится только арена видео.</summary>
internal readonly record struct ReplayMemoryPlan(bool Game, bool Mic, bool Mixed)
{
    internal static ReplayMemoryPlan From(AppSettings settings) =>
        new(settings.CaptureGameAudio, settings.CaptureMicrophone, settings.TrackMode == AudioTrackMode.Mixed);

    internal long AudioBytes(int seconds, bool includeSnapshot)
    {
        long ticks = (seconds + ReplayVideoBuffer.SlackSeconds) * TimeSpan.TicksPerSecond;
        long stereo = ReplayAudioBuffer.TrackCapacityBytes(ReplayAudioBuffer.StereoBitrate, ticks);
        long mono = ReplayAudioBuffer.TrackCapacityBytes(ReplayAudioBuffer.MonoBitrate, ticks);
        // Если записывается только игра, дорожка смеси разделяет её кольцо.
        // При двух источниках микс готовится параллельно с отдельными дорожками.
        long rings = (Game ? stereo : 0) + (Mic ? mono : 0) + (Mic && (Game || Mixed) ? stereo : 0);
        long copy = Mixed && (Game || Mic) ? stereo : (Game ? stereo : 0) + (Mic ? mono : 0);
        return rings + (includeSnapshot ? copy : 0);
    }

    internal int MaximumSeconds(long bitrate, bool onDisk) =>
        MaximumSeconds(bitrate, onDisk, ReplayVideoBuffer.MaximumCapacityBytes);

    internal int MaximumSeconds(long bitrate, bool onDisk, long ramLimit)
    {
        int low = 5, high = Math.Min(1800, ReplayVideoBuffer.MaximumDurationSeconds(bitrate, onDisk));
        while (low < high)
        {
            int seconds = low + (high - low + 1) / 2;
            long ram = AudioBytes(seconds, includeSnapshot: true);
            if (!onDisk) ram += ReplayVideoBuffer.AllocatedCapacityBytes(bitrate, seconds);
            if (ram <= ramLimit) low = seconds;
            else high = seconds - 1;
        }
        return low;
    }
}
