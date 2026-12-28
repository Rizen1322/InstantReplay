using Vortice.MediaFoundation;
using Aura.Core.Audio;
using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Encoding;
using Aura.Core.GameDetection;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Core.Engine;

/// <summary>
/// Часть <see cref="ReplayEngine"/>. Обычная запись в файл («Начать запись»): запуск, остановка, дописывание
/// хвоста и публикация частей.
///
/// Движок разнесён по файлам по смыслу, без изменения поведения: те же поля, те же
/// замки, те же методы. Раньше это был один файл на 2200 строк, где сохранение,
/// диагностика и восстановление захвата шли вперемешку.
/// </summary>
public sealed partial class ReplayEngine
{
    // ---------------- Обычная запись в файл ----------------

    /// <summary>
    /// Начать обычную запись в файл. Если повтор выключен, конвейер поднимается
    /// только ради записи и гасится, когда её остановят.
    ///
    /// Под тем же замком, что и остальной жизненный цикл: метод трогает _pipeline.Encoder,
    /// _audio и _recorder, а параллельный Stop() обнуляет ровно их. Monitor
    /// реентерантен, поэтому вызов из StopLocked и из восстановления проходит.
    /// </summary>
    public void StartRecordingToFile()
    {
        lock (_lifecycle)
        {
            // Запись в файл нельзя начать на заблокированном захвате: конвейера
            // нет, а попытка старта снова упрётся в удерживаемый выход. Честно
            // говорим об этом вместо «не удалось включить повтор».
            if (_state == EngineState.CaptureBlocked) throw CaptureBlockedStartException();
            _continuousRecordingRequested = true;
            // Recovery уже владеет обязанностью поднять конвейер. Здесь достаточно
            // записать пользовательский intent; новый сегмент откроется после старта.
            if (_state == EngineState.Recovering) return;
            // Флаг ставится ДО запуска: иначе на старте конвейера интерфейс и
            // уведомления успели бы решить, что включили повтор.
            bool wasStopped = _state == EngineState.Stopped;
            if (wasStopped) _recordingOnly = true;
            // Новая запись — новый отсчёт. Части одной записи (после пересборки
            // конвейера) время не сбрасывают: оно ставится только если его нет.
            if (_recorder is null) RecordingStartedUtc = null;
            try
            {
                StartRecordingLocked();
                _continuousRecordingRequested = _recorder is not null;
                if (wasStopped)
                {
                    if (_recorder is not null)
                        Log.Info("Recorder", "Запись в файл без повтора: конвейер выключится вместе с записью");
                    else
                    {
                        // Запись не открылась: не оставляем включённым повтор, которого не просили
                        _recordingOnly = false;
                        if (_state != EngineState.Stopped) StopLocked();
                    }
                }
            }
            catch
            {
                _continuousRecordingRequested = false;
                if (wasStopped)
                {
                    _recordingOnly = false;
                    if (_state != EngineState.Stopped) StopLocked();
                }
                throw;
            }
        }
    }

    /// <summary>
    /// Продолжить запись в файл после пересборки конвейера. Неудача (например,
    /// кончилось место) не должна валить саму пересборку: конвейер к этому моменту
    /// уже работает, и ошибка, выпущенная наружу, запустила бы восстановление по
    /// кругу. Запись останавливается, человек видит причину, повтор пишется дальше.
    /// </summary>
    private void ResumeRecordingLocked()
    {
        try
        {
            StartRecordingLocked();
            if (_continuousRecordingRequested && (_recorder is null || _recorderDetached))
                RecordingResumeFailedLocked(Loc.Text("кодировщик не готов", "encoder is not ready"));
        }
        catch (Exception ex) { RecordingResumeFailedLocked(ex.Message); }
    }

    private void RecordingResumeFailedLocked(string reason)
    {
        _continuousRecordingRequested = false;
        RecordingStartedUtc = null;
        if (_recorder is not null) StopRecordingLocked(wait: false);
        else RecordingChanged?.Invoke(false);
        if (_recordingOnly)
        {
            _recordingOnly = false;
            if (_state is not (EngineState.Stopped or EngineState.CaptureBlocked)) StopLocked();
        }
        Log.Warn("Recorder", $"Запись в файл не продолжена: {reason}");
        Warning?.Invoke((Loc.English ? $"Recording stopped: {reason}" : $"Запись в файл остановлена: {reason}"));
    }

    /// <summary>Обработчик кадров энкодера, через который пишет текущая запись.</summary>
    private Action<EncodedFrame>? _recorderFrameHandler;

    /// <summary>Запись отцеплена от энкодера на время пересборки конвейера.</summary>
    private bool _recorderDetached;

    /// <summary>Заголовок кодека, с которым открыта запись: по нему решаем, продолжать ли файл.</summary>
    private byte[]? _recorderSequenceHeader;
    private (VideoCodec Codec, int Width, int Height, int Fps) _recorderStream;

    /// <summary>
    /// Пересборка конвейера: запись отцепляется только от старого энкодера. Файл
    /// остаётся открытым, звук продолжает в него писаться.
    /// </summary>
    private void DetachRecorderLocked()
    {
        if (_recorder is null || _recorderDetached) return;
        if (_pipeline.Encoder is { } encoder && _recorderFrameHandler is { } handler) encoder.FrameEncoded -= handler;
        _recorderFrameHandler = null;
        _recorderDetached = true;
    }

    /// <summary>
    /// Прицепить открытую запись к новому энкодеру. Файл один на всю запись:
    /// раньше каждая пересборка (например, WGC замолчал и захват перешёл на
    /// Desktop Duplication) начинала новый файл. Продолжать можно, только если
    /// поток тот же: кодек, размер, частота и заголовок кодека. Иначе файл
    /// закрывается и начинается следующая часть, как раньше.
    /// </summary>
    private void ReattachRecorderLocked()
    {
        var recorder = _recorder!;
        var encoder = _pipeline.Encoder;
        if (encoder is not { StreamReady: true }) return;   // энкодер ещё не готов — попробуем при следующем старте

        if (_recorderStream != (_bufferCodec, _bufferWidth, _bufferHeight, _bufferFps))
        {
            Log.Info("Recorder", "Формат видео после пересборки другой — запись продолжится новым файлом");
            SplitRecordingLocked();
            return;
        }

        recorder.ResumeAfterGap();
        byte[]? expected = _recorderSequenceHeader;
        bool checkedHeader = false;
        Action<EncodedFrame> handler = null!;
        handler = frame =>
        {
            if (!checkedHeader)
            {
                if (!frame.IsKeyframe) return;
                checkedHeader = true;
                byte[]? header = encoder.TryGetSequenceHeader();
                if (expected is not null && header is not null &&
                    !EncodedStreamCompatibility.SameSequenceHeader(expected, header))
                {
                    // Поток кодека другой — в тот же файл его не положить. Решаем
                    // вне потока энкодера: разделение берёт замок жизненного цикла.
                    encoder.FrameEncoded -= handler;
                    _ = Task.Run(() =>
                    {
                        lock (_lifecycle)
                        {
                            if (!ReferenceEquals(_recorder, recorder) || _recorderFrameHandler != handler) return;
                            Log.Info("Recorder", "Параметры кодека после пересборки другие — запись продолжится новым файлом");
                            SplitRecordingLocked();
                        }
                    });
                    return;
                }
                _recorderSequenceHeader ??= header;
            }
            recorder.OnFrame(frame);
        };
        encoder.FrameEncoded += handler;
        _recorderFrameHandler = handler;
        _recorderDetached = false;
        Log.Info("Recorder", "Запись продолжается в тот же файл после пересборки конвейера");
    }

    /// <summary>Закрыть текущий файл записи и сразу начать следующий.</summary>
    private void SplitRecordingLocked()
    {
        string? failure = null;
        bool wasSplitting = _splittingRecording;
        _splittingRecording = true;
        try
        {
            StopRecordingLocked(wait: false);
            if (_continuousRecordingRequested)
            {
                StartRecordingLocked();
                if (_recorder is null) failure = Loc.Text("кодировщик не готов", "encoder is not ready");
            }
        }
        catch (Exception ex) { failure = ex.Message; }
        finally { _splittingRecording = wasSplitting; }
        if (failure is not null) RecordingResumeFailedLocked(failure);
    }

    /// <summary>
    /// Запись переходит в следующий файл. Для человека это одна запись: без
    /// «Запись сохранена» и «Запись началась» посреди игры, таймер не сбрасывается.
    /// </summary>
    private bool _splittingRecording;

    private void StartRecordingLocked()
    {
        if (_recorder is not null)
        {
            if (_recorderDetached) ReattachRecorderLocked();
            return;
        }
        if (_state == EngineState.Stopped) StartWithFallbackLocked(preserveBuffers: false); // может бросить — наружу, UI покажет
        if (_pipeline.Encoder is not { StreamReady: true }) return;

        var s = _settings.Current;
        // Места нет — запись не начинаем: файл оборвался бы через пару минут.
        DiskSpace.Require(s.SaveRootPath,
                          Math.Max(DiskSpace.RecordingMinimumBytes, s.BitrateBps / 8 * 120),
                          Loc.Text("записи в файл", "recording"));

        string game = GameDetector.DetectForegroundGame();
        // Описание видеодорожки собирается на первом ключевом кадре записи: к нему
        // энкодер уже отдал заголовки кодека.
        var codec = ContainerCodec(_bufferCodec);
        int width = _bufferWidth, height = _bufferHeight, fps = _bufferFps;
        // Заголовок берём у движка, а не у энкодера: файл открывается в потоке
        // писателя, когда энкодер мог уже смениться при восстановлении захвата.
        Func<byte[], Saving.Mp4.Mp4VideoFormat> videoFormat = keyframe =>
            Saving.Mp4.Mp4VideoFormat.FromBitstream(codec, width, height,
                _bufferSequenceHeader ?? [], keyframe) with { FrameRate = fps };

        var audioTracks = new List<(AudioTrackKind, Saving.Mp4.Mp4AudioFormat)>();
        foreach (var kind in ReplaySaver.TracksFor(s.TrackMode, s.CaptureGameAudio, s.CaptureMicrophone))
            if (_audio.FormatOf(kind) is { } format) audioTracks.Add((kind, format));

        string file = ReserveFilePath(game, "recording", DateTime.Now);
        ManualRecorder recorder;
        try
        {
            recorder = new ManualRecorder(file, videoFormat, audioTracks, 10_000_000L / Math.Max(1, fps));
        }
        catch
        {
            ReleaseFilePath(file);
            throw;
        }
        recorder.Faulted += _ =>
        {
            // Пользователь мог уже остановить эту запись и начать другую.
            OnRecorderFaulted(recorder);
        };
        _recorderFrameHandler = recorder.OnFrame;
        _pipeline.Encoder.FrameEncoded += _recorderFrameHandler;
        // Файл начинается с ключевого кадра, а они идут раз в две секунды. Без
        // просьбы запись теряла до двух секунд в начале: нажал «Запись», а в
        // файле первые мгновения отсутствуют.
        _pipeline.Encoder.RequestKeyframe();
        _audio.FrameEncoded += recorder.OnAudio;
        _recorder = recorder;
        RecordingStartedUtc ??= DateTime.UtcNow;
        _recorderNvencStats = NvencStats.Take();
        _recorderDetached = false;
        _recorderSequenceHeader = _bufferSequenceHeader ?? _pipeline.Encoder.TryGetSequenceHeader();
        _recorderStream = (_bufferCodec, _bufferWidth, _bufferHeight, _bufferFps);
        if (!_splittingRecording) RecordingChanged?.Invoke(true);
    }

    private void OnRecorderFaulted(ManualRecorder recorder)
    {
        lock (_lifecycle)
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            StopRecordingToFile(); // Как при ручном «Стоп»: без повтора гасим и конвейер.
        }
    }

    /// <summary>
    /// Остановить обычную запись. Возвращает путь к файлу (null — если не писали).
    /// Дозапись хвоста и финализация контейнера идут в фоне: на десятиминутном файле
    /// это заметное время, и держать на нём UI-поток нельзя. Событие (RecordingSaved
    /// или SaveFailed) приходит, когда файл реально закрыт.
    /// </summary>
    public string? StopRecordingToFile(bool wait = false)
    {
        lock (_lifecycle)
        {
            // Важен даже вызов между двумя сегментами, когда _recorder уже null:
            // recovery не должен после него снова открыть файл.
            _continuousRecordingRequested = false;
            RecordingStartedUtc = null;
            string? file = StopRecordingLocked(wait);
            if (_recordingOnly)
            {
                // Повтор не включали: конвейер был нужен только записи. Файл уже
                // отцеплен от энкодера и дописывается в фоне, так что гасить можно сразу.
                _recordingOnly = false;
                Log.Info("Recorder", "Запись без повтора закончена, конвейер выключаю");
                StopLocked();
            }
            return file;
        }
    }

    /// <summary>
    /// Оборвать запись в файл без сохранения: Aura закрывается ради обновления.
    /// Человек сам нажал «Обновить», дописывать и показывать «Запись сохранена»
    /// незачем, недописанный файл удаляется.
    /// </summary>
    public void DiscardRecordingForExit()
    {
        lock (_lifecycle)
        {
            _continuousRecordingRequested = false;
            RecordingStartedUtc = null;
            var recorder = _recorder;
            if (recorder is null) return;
            _recorder = null;
            var encoder = _pipeline.Encoder;
            if (encoder is not null && _recorderFrameHandler is { } handler) encoder.FrameEncoded -= handler;
            _recorderFrameHandler = null;
            _recorderDetached = false;
            _audio.FrameEncoded -= recorder.OnAudio;
            recorder.Discard();
            try { recorder.Dispose(); } catch { }
            ReleaseFilePath(recorder.FilePath);
            RecordingChanged?.Invoke(false);
        }
    }

    /// <summary>Дождаться, пока микшер сведёт звук до <paramref name="ticks"/> (не дольше секунды).</summary>
    private void WaitForAudioUpTo(long ticks)
    {
        if (ticks == long.MinValue || !_audio.IsRunning) return;
        long need = ticks + ReplayAudioBuffer.FrameTicks * 2;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (_audio.IsRunning && _audio.MixedUpToTicks < need && clock.ElapsedMilliseconds < 1000)
            Thread.Sleep(20);
    }

    /// <summary>Счётчики NVENC в начале записи в файл: в конце печатаем разницу.</summary>
    private NvencStats.Snapshot _recorderNvencStats;

    private string? StopRecordingLocked(bool wait)
    {
        var recorder = _recorder;
        if (recorder is null) return null;
        long cutoff = (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
            (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
        if (!_recorderDetached && !recorder.HasFault) _pipeline.Encoder?.WaitForOutputThrough(cutoff);
        _recorder = null;
        Log.Info("Encoder", $"NVENC за запись: {NvencStats.Take().Since(_recorderNvencStats)}");
        // Одно чтение поля вместо двух: параллельный снос обнулял _pipeline.Encoder ровно
        // между проверкой и использованием
        var encoder = _pipeline.Encoder;
        if (encoder is not null && _recorderFrameHandler is { } handler) encoder.FrameEncoded -= handler;
        _recorderFrameHandler = null;
        _recorderDetached = false;
        // Видео отключено. Звук сводится на 200 мс позже, поэтому от него запись
        // отписывается только когда микшер дойдёт до конца последнего кадра
        recorder.SealVideo();
        bool part = _splittingRecording;
        if (!part) RecordingChanged?.Invoke(false);

        var finish = Task.Run(() =>
        {
            try
            {
                WaitForAudioUpTo(recorder.LastVideoEndTicks);
                _audio.FrameEncoded -= recorder.OnAudio;
                var result = recorder.Finish();

                // Индекс наполняем ТОЛЬКО удачными файлами. Раньше RegisterSaved шёл до
                // проверки Ok, и незакрытые части попадали в библиотеку и в статистику
                // хранилища как полноценные записи — карточка есть, а файла нет.
                if (result.Ok)
                {
                    foreach (var file in result.Files) _storage.RegisterSaved(file);
                    VerifyPublished(result.Files[0], result.Seconds, null);
                    if (part) RecordingPartSaved?.Invoke(result.Files[0]);
                    else RecordingSaved?.Invoke(result.Files[0], Math.Max(result.Seconds, 1));
                    // Записанное целое, но запись оборвалась раньше (кончилось место) —
                    // человек должен узнать, почему файл короче.
                    if (result.Error is { } error) Warning?.Invoke(error);
                }
                else SaveFailed?.Invoke(result.Error ?? Loc.Text("запись не закрылась", "could not finalize the recording"));
            }
            catch (Exception ex)
            {
                Log.Error("Recorder", ex);
                SaveFailed?.Invoke(ex.Message);
            }
            finally
            {
                try { recorder.Dispose(); }
                finally { ReleaseFilePath(recorder.FilePath); }
            }
        });
        lock (_writerTasksSync) _writerTasks.Add(finish);
        _ = finish.ContinueWith(completed =>
        {
            lock (_writerTasksSync) _writerTasks.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (wait) finish.Wait(TimeSpan.FromSeconds(70));
        return recorder.FilePath;
    }
}
