using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Core.Engine;

public sealed partial class ReplayEngine
{
    public (long Generation, long LatestDts, long DurationTicks) ReplayTimeline => _videoBuffer.Timeline;
    public bool ReplayBufferOnDisk => _videoBuffer.OnDisk;
    public long ReplayBufferCapacityBytes => _videoBuffer.CapacityBytes;
    public long BufferDroppedFrames => _videoBuffer.DroppedFrames;
    public long BufferOverflowEvents => _videoBuffer.OverflowEvents;
    public long BufferWaitingForKeyframeFrames => _videoBuffer.WaitingForKeyframeFrames;
    public long BufferWarmupFrames => _videoBuffer.WarmupFrames;
    public TimeSpan BufferLostDuration => TimeSpan.FromTicks(_videoBuffer.LostDurationTicks);

    private void InitializeReplayBuffers(AppSettings settings, bool preserve)
    {
        int seconds = _recordingOnly ? 0 : EffectiveReplaySeconds(settings, warn: !preserve);
        if (preserve) return;
        _audioFormatsAfterStop = null;
        _bufferSequenceHeader = null;
        _trackModeAtRestart = null;
        if (!_recordingOnly) AllocateReplayBuffers(settings, seconds);
    }

    private void AllocateReplayBuffers(AppSettings settings, int seconds)
    {
        _videoBuffer.MaxDurationTicks = TimeSpan.FromSeconds(seconds).Ticks;
        _videoBuffer.Allocate(settings.BitrateBps, seconds, BufferDirectory(settings));
        try
        {
            ConfigureReplayAudioWindow(seconds, settings, allocate: true);
        }
        catch
        {
            _videoBuffer.Release();
            throw;
        }
    }

    // У частей до смены формата свой битрейт. При полном перезапуске
    // бюджет текущего MP4 может оказаться гораздо меньше старого.
    private long PreviousFormatBytes()
    {
        lock (_rescueSync)
            return _rescued.Sum(part => part.Video.TotalBytes + part.Audio.PayloadBytes +
                DiskSpace.ReplayTableBytesPerSecond * (part.Seconds + 1));
    }

    // Под _rescueSync. Снимок прежнего формата уже закреплён и его AAC
    // собран. Файлы текущих сохранений при замене арены не освобождаются.
    private void ClearReplayForFormatChange(long previousPayloadBytes)
    {
        var settings = ActivePipelineSettings;
        long audioBytes = _audioBuffer.TotalBytes;
        long ramInUse = NativeArenaStorage.AllBytes + _audioBuffer.CapacityBytes + audioBytes +
            (_recorder?.QueuedBytes ?? 0) + Interlocked.Read(ref _queuedAudioBytes) +
            _historyAudio.Total;
        var result = _videoBuffer.ClearForFormatChange(settings.BitrateBps, EffectiveReplaySeconds(settings, warn: false),
            BufferDirectory(settings), RequireSpace, ramInUse);

        ConfigureReplayAudioWindow(result.Seconds);

        if (result.FallbackReason is not null)
        {
            Log.Warn("Buffer", $"После смены формата буфер в RAM на {result.Seconds} с: {result.FallbackReason}");
            ReportWarning(Loc.Text(
                $"На диске не удалось создать новый буфер. Повтор продолжается в оперативной памяти, до {result.Seconds} с.",
                $"Could not create a new disk buffer. Replay continues in RAM for up to {result.Seconds} seconds."));
        }

        void RequireSpace(string arena, long capacity)
        {
            int seconds = EffectiveReplaySeconds(settings, warn: false);
            long clip = DiskSpace.ReplayClipBytes(settings, seconds);
            long previous = previousPayloadBytes + audioBytes + PreviousFormatBytes() +
                DiskSpace.ReplayTableBytesPerSecond * (_videoBuffer.MaxDurationTicks / TimeSpan.TicksPerSecond + 1);
            DiskSpace.RequireFormatChange(settings.SaveRootPath, clip, previous, arena, capacity);
        }
    }

    private void EnableReplayDuringRecording()
    {
        var settings = ActivePipelineSettings;
        RequireDiskSpaceForReplay(settings);
        int seconds = EffectiveReplaySeconds(settings, warn: true);
        lock (_rescueSync)
        {
            AllocateReplayBuffers(settings, seconds);
            _audioBuffer.NoteSourceChange(NowTicks());
            _recordingOnly = false;
        }
        _pipeline.Encoder?.RequestKeyframe();
    }

    private void DisableReplayDuringRecording()
    {
        lock (_rescueSync)
        {
            _recordingOnly = true;
            _videoBuffer.Release(); // Закреплённые снимки держат собственные ссылки.
            ReleaseReplayAudioOnStop();
        }
        ExpireRescued(force: true);
    }

    // Под _rescueSync. Ноль означает освобождение при остановке, положительное
    // значение — последний запрошенный размер. Здесь не ждём задачу сохранения.
    private int? _audioWindowAfterRead;

    private void ConfigureReplayAudioWindow(int seconds, AppSettings? sources = null, bool allocate = false)
    {
        lock (_rescueSync)
        {
            bool reading = Volatile.Read(ref _pendingAudioReads) != 0;
            int current = (int)(_audioBuffer.MaxDurationTicks / TimeSpan.TicksPerSecond);
            int retained = reading ? Math.Max(seconds, current) : seconds;
            if (sources is null)
                _audioBuffer.ResizeWindow(retained);
            else if (allocate && !reading)
                _audioBuffer.Allocate(retained, sources.CaptureGameAudio, sources.CaptureMicrophone,
                    sources.TrackMode == AudioTrackMode.Mixed);
            else
                _audioBuffer.Resize(retained, sources.CaptureGameAudio, sources.CaptureMicrophone,
                    sources.TrackMode == AudioTrackMode.Mixed);
            _audioWindowAfterRead = retained > seconds ? seconds : null;
        }
    }

    private void ReleaseReplayAudioOnStop()
    {
        lock (_rescueSync)
        {
            // Stop может быть вызван из обработчика сохранения. В таком случае
            // ожидания самого себя нет, а следующий снимок ещё может читать AAC.
            if (Volatile.Read(ref _pendingAudioReads) != 0) _audioWindowAfterRead = 0;
            else
            {
                _audioBuffer.Release();
                _audioWindowAfterRead = null;
            }
        }
    }

    private void ReleaseInactiveAudioBuffer()
    {
        // Если Stop ожидает очередь под _lifecycle, этот поток не должен его брать.
        // Замок также закрывает гонку между проверкой счётчика и запоминанием цели.
        lock (_rescueSync)
        {
            if (Volatile.Read(ref _pendingAudioReads) != 0) return;
            if (_recordingOnly || _audioWindowAfterRead == 0) _audioBuffer.Release();
            else if (_audioWindowAfterRead is int seconds)
            {
                try { _audioBuffer.ResizeWindow(seconds); }
                catch (OutOfMemoryException ex)
                {
                    // Снимок уже готов. Не срываем публикацию и не обходим очередь
                    // из-за того, что для замены кольца не хватило временной памяти.
                    Log.Warn("Buffer", "Сокращение буфера AAC отложено: " + ex.Message);
                    return;
                }
            }
            _audioWindowAfterRead = null;
        }
    }

    private void BufferReplayAudio(AudioTrackKind kind, ReadOnlySpan<byte> frame, long pts)
    {
        if (!_recordingOnly || Volatile.Read(ref _pendingAudioReads) > 0) _audioBuffer.Add(kind, frame, pts);
    }
}
