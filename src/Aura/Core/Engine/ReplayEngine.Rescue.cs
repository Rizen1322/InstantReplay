using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;

namespace Aura.Core.Engine;

/// <summary>Старые форматы остаются отдельными клипами в том же скользящем окне.</summary>
public sealed partial class ReplayEngine
{
    internal sealed class RescuedPart(
        VideoSnapshot video, Mp4VideoFormat format, AudioSnapshot audio,
        List<(AudioTrackKind Kind, Mp4AudioFormat Format)> tracks, IReadOnlyList<AudioTrackKind> missing,
        long start, long end, string game, DateTime capturedAt, ClipGameHistory history, SharedAudioBytes budget) : IDisposable
    {
        private readonly IDisposable _audioLease = budget.Retain(audio);
        internal VideoSnapshot Video { get; } = video;
        internal Mp4VideoFormat Format { get; } = format;
        internal AudioSnapshot Audio { get; } = audio;
        internal List<(AudioTrackKind Kind, Mp4AudioFormat Format)> AudioTracks { get; } = tracks;
        internal IReadOnlyList<AudioTrackKind> MissingAudio { get; } = missing;
        internal long StartTicks { get; } = start;
        internal long EndTicks { get; } = end;
        internal string Game { get; } = game;
        internal DateTime CapturedAt { get; } = capturedAt;
        public int Seconds => Math.Max(1, (int)Math.Round(TimeSpan.FromTicks(EndTicks - StartTicks).TotalSeconds));

        internal RescuedPart? Intersect(long from, long throughDts)
        {
            if (from >= EndTicks || Video.Count == 0 || Video[0].DtsTicks > throughDts) return null;
            return Select(Video.Slice(from + 1, throughDts));
        }

        internal RescuedPart? After(long dts) => Select(Video.After(dts));

        private RescuedPart? Select(VideoSnapshot video)
        {
            if (video.Count == 0) return null;
            try
            {
                long first = video[0].PtsTicks;
                long end = ReplaySaver.EndTicks(video);
                var audio = Audio.Slice(first, end);
                return new RescuedPart(video, Format, audio,
                    AudioTracks.Where(t => audio[t.Kind] != null).ToList(), MissingAudio, first, end,
                    history.ForClip(first, end) ?? Game, CapturedAt, history, budget);
            }
            catch { video.Dispose(); throw; }
        }

        public void Dispose()
        {
            _audioLease.Dispose();
            Video.Dispose();
        }
    }

    private readonly object _rescueSync = new();
    private readonly List<RescuedPart> _rescued = [];
    private readonly SharedAudioBytes _historyAudio = new();
    private bool _savePreviousFormatOnStop;
    // Audio can restart and _appliedConfig can change before the new encoder
    // delivers its first keyframe. The old video still owns its track selection.
    private AudioTrackMode? _trackModeAtRestart;
    private volatile bool _hasRescuedParts;
    private System.Threading.Timer? _historyExpiry;

    // При полном отказе запуска периодической статистики уже нет. Старый повтор
    // по-прежнему можно сохранить до истечения окна и без работающего захвата.
    private void ScheduleHistoryExpiry()
    {
        lock (_rescueSync)
        {
            if (!_hasRescuedParts || _historyExpiry is not null) return;
            _historyExpiry = new System.Threading.Timer(_ =>
            {
                try
                {
                    ExpireRescued(false);
                    if (!_hasRescuedParts && _state == EngineState.Stopped) ReportState(_state);
                }
                catch (Exception ex) { Log.Warn("Saver", $"Освобождение прежнего формата: {ex.Message}"); }
            }, null, 2_000, 2_000);
        }
    }

    private static long NowTicks() =>
        (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private void RescuePreviousFormat()
    {
        lock (_rescueSync)
        {
            if (_videoBuffer.TotalBytes > 0)
                RescueBufferBeforeFormatChange(_bufferSequenceHeader, _bufferCodec, _bufferWidth, _bufferHeight,
                    _bufferFps, _trackModeAtRestart ?? _appliedConfig?.TrackMode ?? _settings.Current.TrackMode);
            _bufferSequenceHeader = null;
            _trackModeAtRestart = null;
        }
    }

    // Вызывается под _rescueSync при смене заголовка или размеров.
    // Аудио замораживаем вместе с видео до перезапуска микшера.
    private void RescueBufferBeforeFormatChange(byte[]? sequenceHeader, VideoCodec codec, int width, int height,
        int fps, AudioTrackMode trackMode)
    {
        var video = _videoBuffer.PinReplay(long.MaxValue, long.MaxValue, out long token);
        bool retained = false, clearing = false;
        try
        {
            if (video.Count == 0) return;
            var format = Mp4VideoFormat.FromBitstream(ContainerCodec(codec), width, height,
                sequenceHeader ?? [], video[0].Span) with { FrameRate = fps };
            long start = video[0].PtsTicks;
            long end = ReplaySaver.EndTicks(video);
            var missing = new List<AudioTrackKind>();
            var tracks = ReplayTracks(start, end, trackMode, missing);
            var audio = WaitAndSnapshotAudio(start, end, tracks);
            string game = ClipGameOrDesktop(start, end);
            var history = _gameHistory.Snapshot(start, end);
            ResetBuffer();
            var part = new RescuedPart(video, format, audio, tracks, missing, start, end, game, DateTime.Now,
                history, _historyAudio);
            _rescued.Add(part);
            _hasRescuedParts = true;
            retained = true;
            Log.Info("Engine", $"Предыдущий формат: {width}x{height}, {part.Seconds} с, " +
                $"{video.TotalBytes >> 20} МБ, дорожек {tracks.Count}");
            ReportWarning(Loc.Text(
                "Формат изменился. При сохранении повтора предыдущая часть будет отдельным клипом.",
                "The format changed. The previous replay segment will be saved as a separate clip."));
            ExpireRescued(force: false);
        }
        catch (Exception ex)
        {
            Log.Error("Saver", ex);
            ReportWarning(Loc.Text(
                $"Ошибка сохранения истории предыдущего формата: {ex.Message}",
                $"Could not preserve the previous replay format: {ex.Message}"));
            if (clearing && _videoBuffer.TotalBytes > 0) throw;
        }
        finally
        {
            _videoBuffer.ReleaseSnapshot(token);
            if (!retained) video.Dispose();
            if (!clearing) ResetBuffer();
        }

        void ResetBuffer()
        {
            clearing = true;
            if (_savePreviousFormatOnStop) _videoBuffer.Release();
            else ClearReplayForFormatChange(video.TotalBytes);
        }
    }

    // На каждое сохранение выдаём независимые ссылки. Ни успешная публикация,
    // ни отказ всех папок не меняют доступность истории для следующего запроса.
    private RescuedPart[] ClaimRescued(long windowTicks, long endTicks, long throughDts)
    {
        var selected = new List<RescuedPart>();
        lock (_rescueSync)
        {
            try
            {
                foreach (var original in _rescued)
                    if (original.Intersect(endTicks - windowTicks, throughDts) is { } part)
                        selected.Add(part);
                return selected.ToArray();
            }
            catch
            {
                foreach (var part in selected) part.Dispose();
                throw;
            }
        }
    }

    private string PublishRescued(RescuedPart part)
    {
        string reserved = ReserveFilePath(part.Game, "replay", part.CapturedAt);
        try
        {
            string named = Storage.FileNaming.NextAvailablePath(reserved, suffix: " (до смены формата)");
            string published = SaveWithRescue(named, part.Video, part.Format, part.Audio, part.AudioTracks);
            _storage.RegisterSaved(published);
            Log.Info("Engine", $"Предыдущая часть повтора сохранена: {published}");
            return published;
        }
        finally { ReleaseFilePath(reserved); }
    }

    private void DiscardPublishedReplay(long dts)
    {
        lock (_rescueSync)
        {
            _videoBuffer.DiscardThrough(dts);
            for (int i = _rescued.Count - 1; i >= 0; i--)
            {
                var old = _rescued[i];
                if (old.Video[0].DtsTicks > dts) continue;
                var keep = old.After(dts);
                if (keep == null) _rescued.RemoveAt(i);
                else _rescued[i] = keep;
                old.Dispose();
            }
            _hasRescuedParts = _rescued.Count != 0;
        }
    }

    private void ExpireRescued(bool force)
    {
        lock (_rescueSync)
        {
            if (_rescued.Count == 0) return;
            long from = NowTicks() - TimeSpan.FromSeconds(ActiveReplaySeconds).Ticks;
            for (int i = _rescued.Count - 1; i >= 0; i--)
            {
                var old = _rescued[i];
                if (!force && from < old.StartTicks + 2 * TimeSpan.TicksPerSecond && from < old.EndTicks) continue;
                var keep = force ? null : old.Intersect(from, long.MaxValue);
                if (keep == null) _rescued.RemoveAt(i);
                else _rescued[i] = keep;
                old.Dispose();
            }
            while (_rescued.Count > 0 && UnderMediaPressure())
            {
                var oldest = _rescued[0];
                _rescued.RemoveAt(0);
                oldest.Dispose();
                Log.Warn("Saver", $"Освобождено {oldest.Seconds} с старой истории из-за нехватки памяти");
                ReportWarning(Loc.Text(
                    "Недостаточно памяти. Самая ранняя часть повтора больше недоступна.",
                    "Low memory. The oldest replay segment is no longer available."));
            }
            _hasRescuedParts = _rescued.Count != 0;
            if (!_hasRescuedParts || _state == EngineState.Running)
            {
                _historyExpiry?.Dispose();
                _historyExpiry = null;
            }
        }
    }
}
