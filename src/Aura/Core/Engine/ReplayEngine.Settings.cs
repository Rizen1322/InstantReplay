using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Logging;
using Aura.Core.Settings;
using Aura.Core.Saving;
using Aura.Core.Storage;

namespace Aura.Core.Engine;

/// <summary>
/// Часть <see cref="ReplayEngine"/>: реакция на правку настроек записи.
///
/// КАК БЫЛО. Страница «Захват» сохраняет всё одной группой «video», и на любую
/// правку — сменил микрофон, передвинул громкость, поменял длину повтора —
/// конвейер останавливался и собирался заново, а накопленный повтор пропадал.
///
/// КАК СТАЛО. Движок помнит настройки, с которыми собран конвейер, и сравнивает:
/// • формат видео (кодек, разрешение, частота, глубина цвета, монитор) — полная
///   пересборка, старые кадры с новыми смешать нельзя;
/// • битрейт, курсор — пересборка захвата и энкодера с СОХРАНЕНИЕМ буфера:
///   совместимость проверяется по заголовку кодека на первом ключевом кадре;
/// • длина повтора, место буфера — арена меняет размер, кадры переписываются в новую;
/// • устройства и дорожки звука — перезапускается только звук;
/// • громкость, шумодав — на лету, без перезапуска вовсе.
/// </summary>
public sealed partial class ReplayEngine
{
    /// <summary>Настройки, от которых зависит собранный конвейер.</summary>
    private sealed record PipelineConfig(
        VideoCodec Codec, int Height, int Fps, VideoBitDepth BitDepth, int Monitor, string? MonitorId,
        int BitrateMbps, BitrateMode BitrateMode, bool Cursor,
        int ReplaySeconds, bool OnDisk,
        bool Game, bool Mic, AudioTrackMode TrackMode, string? RenderDevice, string? CaptureDevice, int MicrophoneChannel, string? GameProcess)
    {
        public static PipelineConfig From(AppSettings s) => new(
            s.Codec, s.VerticalResolution, s.Fps, s.BitDepth, s.MonitorIndex, s.MonitorDeviceId,
            s.BitrateMbps, s.BitrateMode, s.RecordCursor,
            s.ReplayLengthSeconds, s.ReplayBufferOnDisk,
            s.CaptureGameAudio, s.CaptureMicrophone, s.TrackMode, s.RenderDeviceId, s.CaptureDeviceId, s.MicrophoneChannel, s.GameAudioProcess);

        public AppSettings WithLiveSettings(AppSettings current)
        {
            var result = current.ShallowCopy();
            result.Codec = Codec;
            result.VerticalResolution = Height;
            result.Fps = Fps;
            result.BitDepth = BitDepth;
            result.MonitorIndex = Monitor;
            result.MonitorDeviceId = MonitorId;
            result.BitrateMbps = BitrateMbps;
            result.BitrateMode = BitrateMode;
            result.RecordCursor = Cursor;
            result.ReplayLengthSeconds = ReplaySeconds;
            result.ReplayBufferOnDisk = OnDisk;
            result.CaptureGameAudio = Game;
            result.CaptureMicrophone = Mic;
            result.TrackMode = TrackMode;
            result.RenderDeviceId = RenderDevice;
            result.CaptureDeviceId = CaptureDevice;
            result.MicrophoneChannel = MicrophoneChannel;
            result.GameAudioProcess = GameProcess;
            return result;
        }

        public bool FormatDiffers(PipelineConfig o) =>
            Codec != o.Codec || Height != o.Height || Fps != o.Fps || BitDepth != o.BitDepth ||
            MonitorId != o.MonitorId || (string.IsNullOrEmpty(MonitorId) && Monitor != o.Monitor);

        public bool EncoderDiffers(PipelineConfig o) =>
            BitrateMbps != o.BitrateMbps || BitrateMode != o.BitrateMode || Cursor != o.Cursor;

        public bool BufferDiffers(PipelineConfig o) =>
            ReplaySeconds != o.ReplaySeconds || OnDisk != o.OnDisk || BitrateMbps != o.BitrateMbps;

        public bool AudioDiffers(PipelineConfig o) =>
            Game != o.Game || Mic != o.Mic || RenderDevice != o.RenderDevice || CaptureDevice != o.CaptureDevice ||
            MicrophoneChannel != o.MicrophoneChannel || GameProcess != o.GameProcess || TrackMode != o.TrackMode;

        public bool TracksDiffer(PipelineConfig other) =>
            !ReplaySaver.TracksFor(TrackMode, Game, Mic)
                .SequenceEqual(ReplaySaver.TracksFor(other.TrackMode, other.Game, other.Mic));
    }

    private PipelineConfig? _appliedConfig;
    // SettingsManager сохраняет запрос до уведомления движка. Если проверка
    // места его отклонила, автовосстановление продолжает прежний профиль.
    // Громкость, путь сохранения и другие живые настройки остаются актуальными.
    private volatile PipelineConfig? _profileBeforeRejectedChange;
    private AppSettings ActivePipelineSettings =>
        _profileBeforeRejectedChange?.WithLiveSettings(_settings.Current) ?? _settings.Current;
    private int ActiveReplaySeconds => _profileBeforeRejectedChange?.ReplaySeconds ?? _settings.Current.ReplayLengthSeconds;
    private AudioTrackMode ActiveTrackMode => _profileBeforeRejectedChange?.TrackMode ?? _settings.Current.TrackMode;
    private bool _requiresRestart;

    private void OnSettingsChanged(string group)
    {
        // Громкость и шумодав — на лету, без всякого перезапуска
        if (group is "" or "video" or "audio" or "audio-live" or "hotkeys")
            ApplyLiveAudioSettings(_settings.Current);

        if (group is not ("" or "video" or "audio" or "replay")) return;

        // Под одним замком: между остановом и стартом не должен вклиниться ни хоткей
        // сохранения, ни вотчдог со своим перезапуском.
        lock (_lifecycle)
        {
            if (_state is EngineState.Stopped or EngineState.CaptureBlocked)
            {
                // После неудачного перезапуска повторное «Применить» не должно
                // выдавать отсутствие работающего конвейера за успешный запуск.
                if (!_requiresRestart) return;
                string message = Loc.Text("Для применения настроек запустите повтор или запись заново.",
                    "Start replay or recording to resume capture with the new settings.");
                ReportWarning(message);
                throw new InvalidOperationException(message);
            }
            var now = PipelineConfig.From(_settings.Current);
            var was = _appliedConfig;
            if (was == now)
            {
                _profileBeforeRejectedChange = null;
                return;
            }

            try
            {
                if (was is null || was.FormatDiffers(now))
                {
                    Log.Info("Engine", "Формат видео изменился — пересобираю конвейер с нуля");
                    RebuildVideoPipelineLocked();
                    return;
                }

                if (_state == EngineState.Recovering)
                {
                    // Пересборку ведёт восстановление; новые значения возьмутся на его
                    // старте. Размер буфера и звук меняем сразу.
                    Log.Info("Engine", "Настройки изменились во время восстановления — применю по ходу");
                }

                bool audioChanged = was.AudioDiffers(now);
                bool newLimit = audioChanged && !_recordingOnly && _videoBuffer.MaxDurationTicks !=
                    TimeSpan.FromSeconds(EffectiveReplaySeconds(_settings.Current, warn: false)).Ticks;
                if (was.BufferDiffers(now) || newLimit) ApplyBufferSize(resizeAudio: !audioChanged);
                else CheckReplayProfileSpace(resize: false);
                if (audioChanged) ChangeAudioLocked(was.TracksDiffer(now));
                if (was.EncoderDiffers(now) && _state != EngineState.Recovering) RestartEncoderLocked();
                _appliedConfig = now;
            }
            catch (Exception ex)
            {
                if ((_state is EngineState.Stopped or EngineState.CaptureBlocked) && !_stopRequested)
                {
                    _requiresRestart = true;
                    ScheduleHistoryExpiry();
                }
                Log.Error("Engine", ex);
                ReportWarning((Loc.English ? $"Could not apply settings: {ex.Message}" : $"Настройки не применились: {ex.Message}"));
                throw;
            }
        }
    }

    // Одинаковая граница сохранения нужна при смене формата и при переходе к
    // запасному запуску, если прежний источник не удалось открыть заново.
    private void StopForRebuildLocked(bool wasRecording)
    {
        _splittingRecording = wasRecording;
        _savePreviousFormatOnStop = !_recordingOnly;
        try { StopLocked(); }
        finally
        {
            _splittingRecording = false;
            _savePreviousFormatOnStop = false;
        }
    }

    private void RebuildVideoPipelineLocked()
    {
        // Запись в файл продолжается в новом файле: старый с другим
        // разрешением или кодеком дописать нельзя. Раньше смена формата
        // молча обрывала запись, а в режиме записи без повтора конвейер
        // после этого крутился вхолостую с выключенным повтором.
        bool wasRecording = _recorder is not null || _continuousRecordingRequested;
        bool recordingOnly = _recordingOnly;
        DateTime? startedAt = RecordingStartedUtc;
        StopForRebuildLocked(wasRecording);
        if (recordingOnly && !wasRecording)
        {
            _recordingOnly = false;
            return;
        }
        _recordingOnly = recordingOnly;
        bool resumeAttempted = false;
        try
        {
            StartWithFallbackLocked(preserveBuffers: false);
            if (wasRecording && _state != EngineState.Stopped)
            {
                _continuousRecordingRequested = true;
                RecordingStartedUtc = startedAt;
                _splittingRecording = true;
                resumeAttempted = true;
                try { ResumeRecordingLocked(); }
                finally { _splittingRecording = false; }
            }
        }
        finally
        {
            // Запись не продолжилась (конвейер не поднялся, нет места):
            // интерфейс должен узнать, что она кончилась. Закрытие
            // первой части об этом не сообщало, оно считалось продолжением.
            if (wasRecording && !resumeAttempted && _recorder is null)
            {
                _continuousRecordingRequested = false;
                RecordingStartedUtc = null;
                NotifyObservers(RecordingChanged, send => send(false));
                if (_recordingOnly)
                {
                    _recordingOnly = false;
                    if (_state != EngineState.Stopped) StopLocked();
                }
            }
        }
    }

    private void ApplyLiveAudioSettings(AppSettings s)
    {
        _audio.MicrophoneChannel = s.MicrophoneChannel;
        _audio.MicNoiseGate = s.MicNoiseSuppression;
        _audio.MicNeuralDenoise = s.MicNeuralNoiseSuppression;
        _audio.MicGateThresholdDb = s.MicNoiseGateDb;
        _audio.GameVolume = s.GameVolumePercent / 100f;
        _audio.MicVolume = s.MicVolumePercent / 100f;
        bool pushToTalk = s.HasPushToTalk;
        if (s.InvalidPushToTalk || _audio.PushToTalkEnabled != pushToTalk) _audio.PushToTalk.Clear();
        if (_audio.PushToTalkEnabled != pushToTalk)
            Log.Info("Audio", pushToTalk ? $"Push-to-talk: микрофон пишется, пока зажата {s.HotkeyPushToTalk}"
                                         : "Push-to-talk выключен, микрофон пишется всегда");
        _audio.PushToTalkEnabled = pushToTalk;
    }

    private static bool UseDiskBuffer(AppSettings s) => s.ReplayBufferOnDisk;

    /// <summary>Длина повтора, которая реально помещается в арену.</summary>
    private int EffectiveReplaySeconds(AppSettings s, bool warn)
    {
        bool onDisk = UseDiskBuffer(s);
        int max = ReplayMemoryPlan.From(s).MaximumSeconds(s.BitrateBps, onDisk);
        int effective = Math.Min(s.ReplayLengthSeconds, max);
        if (warn && effective < s.ReplayLengthSeconds)
        {
            Log.Warn("Engine", $"Повтор {s.ReplayLengthSeconds} с не помещается в арену при " +
                               $"{s.BitrateMbps} Мбит/с — ограничен до {effective} с");
            var limit = TimeSpan.FromSeconds(effective);
            ReportWarning(Loc.English
                ? $"Replay limited to {limit:m\\:ss}: " + (onDisk ? "not enough disk space for the buffer" : "not enough RAM")
                : $"Длина повтора ограничена до {limit:m\\:ss}: " + (onDisk ? "не хватает места под буфер" : "не хватает оперативной памяти"));
        }
        return effective;
    }

    /// <summary>Папка файла буфера, если он на диске; null — буфер в памяти.</summary>
    private string? BufferDirectory(AppSettings s) =>
        UseDiskBuffer(s) ? ReplayVideoBuffer.DiskDirectory : null;

    /// <summary>
    /// Хватает ли места, чтобы включить повтор: под клип в папке записей, а для
    /// буфера на диске — ещё и под сам буфер.
    /// </summary>
    private void RequireDiskSpaceForReplay(AppSettings s, bool resize = false, Func<string, long?>? free = null)
    {
        int seconds = EffectiveReplaySeconds(s, warn: false);
        long arena = UseDiskBuffer(s)
            ? ReplayVideoBuffer.AllocatedCapacityBytes(s.BitrateBps, seconds, onDisk: true)
            : 0;
        // При переносе сосуществуют два отображения. Свободное место уже
        // учитывает старое. Повторно используемое отображение ничего не добавляет.
        if (resize && _videoBuffer.OnDisk && _videoBuffer.CapacityBytes == arena) arena = 0;
        long clip = DiskSpace.ReplayClipBytes(s, seconds);
        DiskSpace.RequireReplay(s.SaveRootPath, checked(clip + PreviousFormatBytes()), BufferDirectory(s), arena, free: free);
    }

    private void CheckReplayProfileSpace(bool resize, Func<string, long?>? free = null)
    {
        var s = _settings.Current;
        var previous = _appliedConfig;
        try
        {
            if (!_recordingOnly)
            {
                if (resize) RequireDiskSpaceForReplay(s, resize: true, free: free);
                else if (previous != null && previous.BitrateMode != s.BitrateMode)
                    DiskSpace.RequireReplayModeChange(s, previous.BitrateMode,
                        (int)(_videoBuffer.MaxDurationTicks / TimeSpan.TicksPerSecond), PreviousFormatBytes(), free);
            }
        }
        catch
        {
            _profileBeforeRejectedChange = previous;
            throw;
        }
        // Только отказ до замены ресурсов гарантирует, что весь старый
        // профиль ещё действует. Ошибки последующих этапов обрабатываются там.
        _profileBeforeRejectedChange = null;
    }

    private void ApplyBufferSize(bool resizeAudio)
    {
        CheckReplayProfileSpace(resize: true);
        if (_recordingOnly) return;
        var s = _settings.Current;

        int seconds = EffectiveReplaySeconds(s, warn: true);
        if (!_videoBuffer.Resize(s.BitrateBps, seconds, BufferDirectory(s), keepReaders: true))
        {
            Log.Warn("Engine", "Арену не удалось пересоздать с сохранением — начинаю буфер заново");
            _videoBuffer.Allocate(s.BitrateBps, seconds, BufferDirectory(s));
            _bufferSequenceHeader = null;
            _pipeline.Encoder?.RequestKeyframe();
            ReportWarning(Loc.Text("После изменения размера повтор накапливается заново.",
                "After resizing, the replay buffer is filling from scratch."));
        }
        lock (_rescueSync)
        {
            _videoBuffer.MaxDurationTicks = TimeSpan.FromSeconds(seconds).Ticks;
            ConfigureReplayAudioWindow(seconds, resizeAudio ? s : null);
        }
    }

    private void ChangeAudioLocked(bool newTracks)
    {
        bool split = newTracks && _recorder is not null && _continuousRecordingRequested;
        if (split) FinishRecordingPartLocked();
        try { RestartAudioLocked(); }
        catch (Exception ex)
        {
            _audio.Stop();
            if (split) RecordingResumeFailedLocked(ex.Message);
            else ScheduleAudioRecovery(_audio.Generation, ex.Message);
            throw;
        }

        if (!split || _state == EngineState.Recovering) return;
        _splittingRecording = true;
        try { ResumeRecordingLocked(); }
        finally { _splittingRecording = false; }
    }

    private readonly Queue<long> _audioRestarts = new();

    // Уведомление с потока микшера. Сам микшер должен успеть выйти до Join в Stop.
    private void ScheduleAudioRecovery(int generation, string reason)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                int attempt;
                lock (_lifecycle)
                {
                    if (!CanRecover()) return;
                    long now = Environment.TickCount64;
                    while (_audioRestarts.TryPeek(out long at) && now - at >= 60_000)
                        _audioRestarts.Dequeue();
                    attempt = _audioRestarts.Count;
                    if (attempt >= 3)
                    {
                        SnapshotAudioFormatsBeforeStop();
                        _audio.Stop();
                        _audioBuffer.SuspendSources(NowTicks());
                        ReportWarning(Loc.Text(
                            "Не удалось восстановить звук. Запись идёт без звука. Проверьте устройства в настройках.",
                            "Could not restart audio. Recording is muted. Check your audio devices in Settings."));
                        return;
                    }
                    _audioRestarts.Enqueue(now);
                }
                if (attempt == 0) ReportWarning(Loc.Text(
                    "Запись звука прервалась. Восстанавливаем звук.", "Audio interrupted. Restarting audio."));
                Log.Warn("Audio", $"Перезапуск {attempt + 1} из 3: {reason}");
                await Task.Delay(250 << attempt).ConfigureAwait(false);
                lock (_lifecycle)
                {
                    if (!CanRecover()) return;
                    try { RestartAudioLocked(); return; }
                    catch (Exception ex)
                    {
                        Log.Error("Audio", ex);
                        _audio.Stop();
                        generation = _audio.Generation;
                        reason = ex.Message;
                    }
                }
            }

            bool CanRecover() => _audio.Generation == generation && !_audio.IsRunning &&
                _state is EngineState.Running or EngineState.Saving or EngineState.Recovering &&
                    ActivePipelineSettings is { CaptureGameAudio: true } or { CaptureMicrophone: true };
        });
    }

    /// <summary>Сменились устройства или набор дорожек звука: перезапускается только звук.</summary>
    private void RestartAudioLocked()
    {
        var s = ActivePipelineSettings;
        Log.Info("Engine", "Настройки звука изменились — перезапускаю только звук, видео продолжает писаться");
        SnapshotAudioFormatsBeforeStop();
        _audio.FinishInput();
        if (!_recordingOnly || Volatile.Read(ref _pendingAudioReads) != 0) _audioBuffer.SuspendSources(NowTicks());
        if (!_recordingOnly)
        {
            lock (_rescueSync)
            {
                int seconds = (int)(_videoBuffer.MaxDurationTicks / TimeSpan.TicksPerSecond);
                ConfigureReplayAudioWindow(seconds > 0 ? seconds : EffectiveReplaySeconds(s, warn: false), s);
            }
        }
        ApplyLiveAudioSettings(s);
        if (s.CaptureGameAudio || s.CaptureMicrophone)
            _audio.Start(s.CaptureGameAudio, s.CaptureMicrophone, s.RenderDeviceId, s.CaptureDeviceId, s.GameAudioProcess, s.TrackMode == AudioTrackMode.Mixed);
        if (!_recordingOnly) _audioBuffer.NoteSourceChange(_audio.IsRunning ? _audio.StartedAtTicks : NowTicks());
    }

    /// <summary>
    /// Сменился битрейт или курсор: захват и энкодер собираются заново, но буфер
    /// остаётся — так же, как при автовосстановлении захвата. Если новый поток
    /// окажется несовместим со старым, предыдущий формат сохранится
    /// отдельной частью до выхода из окна повтора.
    /// </summary>
    private void RestartEncoderLocked()
    {
        CaptureBackend backend = _captureBackend;
        GameCaptureTarget? target = ActiveCaptureTarget();
        Log.Info("Engine", "Битрейт или курсор изменились — пересобираю энкодер, повтор сохраняется");

        StopLocked(PipelineStopIntent.CaptureRestart);
        try
        {
            StartLocked(preserveBuffers: true, backend,
                        backend == CaptureBackend.MinecraftOpenGl ? target : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_stopRequested)
        {
            Log.Warn("Engine", $"Прежний источник не запустился ({ex.Message}) — выбираю заново");
            RebuildVideoPipelineLocked();
            return;
        }
        if (_continuousRecordingRequested) ResumeRecordingLocked();
    }
}
