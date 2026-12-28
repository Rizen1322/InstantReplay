using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Logging;
using Aura.Core.Settings;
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
/// • громкость, шумодав, режим дорожек — на лету, без перезапуска вовсе.
/// </summary>
public sealed partial class ReplayEngine
{
    /// <summary>Настройки, от которых зависит собранный конвейер.</summary>
    private sealed record PipelineConfig(
        VideoCodec Codec, int Height, int Fps, VideoBitDepth BitDepth, int Monitor, string? MonitorId,
        int BitrateMbps, BitrateMode BitrateMode, bool Cursor,
        int ReplaySeconds, bool OnDisk,
        bool Game, bool Mic, string? RenderDevice, string? CaptureDevice, string? GameProcess)
    {
        public static PipelineConfig From(AppSettings s) => new(
            s.Codec, s.VerticalResolution, s.Fps, s.BitDepth, s.MonitorIndex, s.MonitorDeviceId,
            s.BitrateMbps, s.BitrateMode, s.RecordCursor,
            s.ReplayLengthSeconds, s.ReplayBufferOnDisk,
            s.CaptureGameAudio, s.CaptureMicrophone, s.RenderDeviceId, s.CaptureDeviceId, s.GameAudioProcess);

        public bool FormatDiffers(PipelineConfig o) =>
            Codec != o.Codec || Height != o.Height || Fps != o.Fps || BitDepth != o.BitDepth ||
            MonitorId != o.MonitorId || (string.IsNullOrEmpty(MonitorId) && Monitor != o.Monitor);

        public bool EncoderDiffers(PipelineConfig o) =>
            BitrateMbps != o.BitrateMbps || BitrateMode != o.BitrateMode || Cursor != o.Cursor;

        public bool BufferDiffers(PipelineConfig o) =>
            ReplaySeconds != o.ReplaySeconds || OnDisk != o.OnDisk || BitrateMbps != o.BitrateMbps;

        public bool AudioDiffers(PipelineConfig o) =>
            Game != o.Game || Mic != o.Mic || RenderDevice != o.RenderDevice || CaptureDevice != o.CaptureDevice ||
            GameProcess != o.GameProcess;
    }

    private PipelineConfig? _appliedConfig;

    private void OnSettingsChanged(string group)
    {
        // Громкость и шумодав — на лету, без всякого перезапуска
        if (group is "" or "video" or "audio" or "audio-live" or "hotkeys")
            ApplyLiveAudioSettings(_settings.Current);

        if (group is not ("" or "video" or "audio" or "replay")) return;
        // В терминальной блокировке конвейера нет, а StopLocked(UserStop) из этой
        // ветки освободил бы накопленный RAM-повтор. Новые настройки применятся
        // при следующем запуске Aura — сохранить клип важнее.
        if (_state is EngineState.Stopped or EngineState.CaptureBlocked) return;

        // Под одним замком: между остановом и стартом не должен вклиниться ни хоткей
        // сохранения, ни вотчдог со своим перезапуском.
        lock (_lifecycle)
        {
            if (_state is EngineState.Stopped or EngineState.CaptureBlocked) return;
            var now = PipelineConfig.From(_settings.Current);
            var was = _appliedConfig;
            if (was == now) return;

            try
            {
                if (was is null || was.FormatDiffers(now))
                {
                    Log.Info("Engine", "Формат видео изменился — пересобираю конвейер с нуля");
                    // Запись в файл продолжается в новом файле: старый с другим
                    // разрешением или кодеком дописать нельзя. Раньше смена формата
                    // молча обрывала запись, а в режиме записи без повтора конвейер
                    // после этого крутился вхолостую с выключенным повтором.
                    bool wasRecording = _recorder is not null || _continuousRecordingRequested;
                    bool recordingOnly = _recordingOnly;
                    DateTime? startedAt = RecordingStartedUtc;
                    _splittingRecording = wasRecording;
                    try { StopLocked(); }
                    finally { _splittingRecording = false; }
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
                            RecordingChanged?.Invoke(false);
                            if (_recordingOnly)
                            {
                                _recordingOnly = false;
                                if (_state != EngineState.Stopped) StopLocked();
                            }
                        }
                    }
                    return;
                }

                if (_state == EngineState.Recovering)
                {
                    // Пересборку ведёт восстановление; новые значения возьмутся на его
                    // старте. Размер буфера и звук меняем сразу.
                    Log.Info("Engine", "Настройки изменились во время восстановления — применю по ходу");
                }

                if (was.BufferDiffers(now)) ApplyBufferSize(now);
                if (was.AudioDiffers(now)) RestartAudioLocked();
                if (was.EncoderDiffers(now) && _state != EngineState.Recovering) RestartEncoderLocked();
                _appliedConfig = now;
            }
            catch (Exception ex)
            {
                Log.Error("Engine", ex);
                Warning?.Invoke((Loc.English ? $"Could not apply settings: {ex.Message}" : $"Настройки не применились: {ex.Message}"));
            }
        }
    }

    private void ApplyLiveAudioSettings(AppSettings s)
    {
        _audio.MicNoiseGate = s.MicNoiseSuppression;
        _audio.MicNeuralDenoise = s.MicNeuralNoiseSuppression;
        _audio.MicGateThresholdDb = s.MicNoiseGateDb;
        _audio.GameVolume = s.GameVolumePercent / 100f;
        _audio.MicVolume = s.MicVolumePercent / 100f;
        bool pushToTalk = !string.IsNullOrWhiteSpace(s.HotkeyPushToTalk);
        if (_audio.PushToTalkEnabled != pushToTalk)
            Log.Info("Audio", pushToTalk ? $"Push-to-talk: микрофон пишется, пока зажата {s.HotkeyPushToTalk}"
                                         : "Push-to-talk выключен, микрофон пишется всегда");
        _audio.PushToTalkEnabled = pushToTalk;
    }

    /// <summary>Длина повтора, которая реально помещается в арену.</summary>
    /// <summary>
    /// Буфер на диске: если так выбрано в настройках, а ещё всегда при записи в файл
    /// без повтора. Ради одной записи держать арену на сотни мегабайт в памяти
    /// незачем: повтор человек не включал, а файл пишется на диск и так.
    /// </summary>
    private bool UseDiskBuffer(AppSettings s) => s.ReplayBufferOnDisk || _recordingOnly;

    private int EffectiveReplaySeconds(AppSettings s, bool warn)
    {
        bool onDisk = UseDiskBuffer(s);
        int max = ReplayVideoBuffer.MaximumDurationSeconds(s.BitrateBps, onDisk);
        int effective = Math.Min(s.ReplayLengthSeconds, max);
        if (warn && effective < s.ReplayLengthSeconds)
        {
            Log.Warn("Engine", $"Повтор {s.ReplayLengthSeconds} с не помещается в арену при " +
                               $"{s.BitrateMbps} Мбит/с — ограничен до {effective} с");
            var limit = TimeSpan.FromSeconds(effective);
            Warning?.Invoke(Loc.English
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
    private void RequireDiskSpaceForReplay(AppSettings s)
    {
        DiskSpace.Require(s.SaveRootPath, DiskSpace.ReplayClipBytes(s.BitrateBps, s.ReplayLengthSeconds),
                          Loc.Text("сохранения повтора", "saving the replay"));
        if (UseDiskBuffer(s))
        {
            int seconds = Math.Min(s.ReplayLengthSeconds, ReplayVideoBuffer.MaximumDurationSeconds(s.BitrateBps, true));
            DiskSpace.Require(ReplayVideoBuffer.DiskDirectory,
                              ReplayVideoBuffer.AllocatedCapacityBytes(s.BitrateBps, seconds, onDisk: true),
                              Loc.Text("буфера повтора на диске", "the on-disk replay buffer"));
        }
    }

    /// <summary>Новая длина или место буфера: арена меняет размер, кадры переезжают.</summary>
    private void ApplyBufferSize(PipelineConfig now)
    {
        var s = _settings.Current;
        if (UseDiskBuffer(s)) RequireDiskSpaceForReplay(s);

        // Пока пишется клип, его кадры держат арену — ждём, потом меняем размер.
        WaitForPendingWrites();

        int seconds = EffectiveReplaySeconds(s, warn: true);
        if (!_videoBuffer.Resize(s.BitrateBps, seconds, BufferDirectory(s)))
        {
            Log.Warn("Engine", "Арену не удалось пересоздать с сохранением — начинаю буфер заново");
            _videoBuffer.Allocate(s.BitrateBps, seconds, BufferDirectory(s));
            _bufferSequenceHeader = null;
        }
        _videoBuffer.MaxDurationTicks = TimeSpan.FromSeconds(seconds).Ticks;
        _audioBuffer.MaxDurationTicks = _videoBuffer.MaxDurationTicks;
        _audioBuffer.Resize(seconds, s.CaptureGameAudio, s.CaptureMicrophone);
    }

    /// <summary>Сменились устройства или набор дорожек звука: перезапускается только звук.</summary>
    private void RestartAudioLocked()
    {
        var s = _settings.Current;
        Log.Info("Engine", "Настройки звука изменились — перезапускаю только звук, видео продолжает писаться");
        _audio.Stop();
        _audioBuffer.Resize(EffectiveReplaySeconds(s, warn: false), s.CaptureGameAudio, s.CaptureMicrophone);
        ApplyLiveAudioSettings(s);
        if (s.CaptureGameAudio || s.CaptureMicrophone)
            _audio.Start(s.CaptureGameAudio, s.CaptureMicrophone, s.RenderDeviceId, s.CaptureDeviceId, s.GameAudioProcess);
    }

    /// <summary>
    /// Сменился битрейт или курсор: захват и энкодер собираются заново, но буфер
    /// остаётся — так же, как при автовосстановлении захвата. Если новый поток
    /// окажется несовместим со старым (другой заголовок кодека), буфер очистится
    /// сам на первом ключевом кадре.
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
            if (_continuousRecordingRequested) ResumeRecordingLocked();
        }
        catch (Exception ex)
        {
            // Тот же источник не поднялся (окно игры закрылось и т. п.) — обычный
            // полный старт с выбором источника.
            Log.Warn("Engine", $"Пересборка с сохранением не удалась ({ex.Message}) — запускаю заново");
            // Намерение человека переживает полный перезапуск: шла запись в файл —
            // она продолжится новым файлом, а не оборвётся молча. Раньше обычный
            // StopLocked закрывал запись, и после старта её уже никто не возобновлял.
            bool keepRecording = _continuousRecordingRequested;
            bool recordingOnly = _recordingOnly;
            if (_state != EngineState.Stopped) StopLocked();
            StartWithFallbackLocked(preserveBuffers: false);
            _recordingOnly = recordingOnly;
            if (keepRecording)
            {
                _continuousRecordingRequested = true;
                ResumeRecordingLocked();
            }
        }
    }
}
