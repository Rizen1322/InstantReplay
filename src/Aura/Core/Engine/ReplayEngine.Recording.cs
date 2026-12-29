using Vortice.MediaFoundation;
using Aura.Core.Audio;
using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Encoding;
using Aura.Core.GameDetection;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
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
    public void StartRecordingToFile() => StartRequestedRecording(CaptureRecordingStart());

    // Команда может ждать UI или замка конвейера дольше, чем живёт отдельная
    // часть записи. «Стоп» отменяет все старты, принятые до него, включая
    // автоматическое продолжение в промежутке между двумя файлами.
    internal readonly record struct RecordingStart(long StopRevision);
    internal readonly record struct RecordingStop(long Revision);
    private long _stopRecordingRevision;
    private long _acceptedStopRevision;
    private bool RecordingStopPending => Volatile.Read(ref _stopRecordingRevision) != _acceptedStopRevision;
    internal RecordingStart CaptureRecordingStart() => new(Volatile.Read(ref _stopRecordingRevision));

    internal void StartRequestedRecording(RecordingStart request)
    {
        lock (_lifecycle)
        {
            if (request.StopRevision != Volatile.Read(ref _stopRecordingRevision)) return;
            if (RecordingStopPending && IsRecordingToFile) return;
            _acceptedStopRevision = request.StopRevision;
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
        if (RecordingStopPending) return;
        try
        {
            StartRecordingLocked();
            if (!RecordingStopPending && _continuousRecordingRequested && (_recorder is null || _recorderDetached))
                RecordingResumeFailedLocked(Loc.Text("кодировщик не готов", "encoder is not ready"));
        }
        catch (Exception ex) { RecordingResumeFailedLocked(ex.Message); }
    }

    private void RecordingResumeFailedLocked(string reason)
    {
        _continuousRecordingRequested = false;
        RecordingStartedUtc = null;
        if (_recorder is not null) StopRecordingLocked(wait: false);
        else NotifyObservers(RecordingChanged, send => send(false));
        if (_recordingOnly)
        {
            _recordingOnly = false;
            if (_state is not (EngineState.Stopped or EngineState.CaptureBlocked)) StopLocked();
        }
        Log.Warn("Recorder", $"Запись в файл не продолжена: {reason}");
        ReportWarning((Loc.English ? $"Recording stopped: {reason}" : $"Запись в файл остановлена: {reason}"));
    }

    /// <summary>Обработчик кадров энкодера, через который пишет текущая запись.</summary>
    private Action<EncodedFrame>? _recorderFrameHandler;

    /// <summary>Запись отцеплена от энкодера на время пересборки конвейера.</summary>
    private bool _recorderDetached;

    private RecordingFormat? _recorderFormat;

    /// <summary>
    /// Пересборка конвейера: запись отцепляется только от старого энкодера. Файл
    /// остаётся открытым, звук продолжает в него писаться.
    /// </summary>
    private void DetachRecorderLocked()
    {
        if (_recorder is null || _recorderDetached) return;
        if (_pipeline.Encoder is { } encoder && _recorderFrameHandler is { } handler) encoder.FrameEncoded -= handler;
        Volatile.Write(ref _recorderFrameHandler, null);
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

        if (_recorderFormat is not { } format ||
            !format.Matches(ContainerCodec(_bufferCodec), _bufferWidth, _bufferHeight, _bufferFps))
        {
            Log.Info("Recorder", "Формат видео после пересборки другой — запись продолжится новым файлом");
            SplitRecordingLocked();
            return;
        }

        recorder.ResumeAfterGap();
        AttachRecorderLocked(recorder, encoder, format);
        Log.Info("Recorder", "Запись продолжается в тот же файл после пересборки конвейера");
    }

    private void AttachRecorderLocked(ManualRecorder recorder, VideoEncoder encoder, RecordingFormat format)
    {
        bool confirmed = false;
        Action<EncodedFrame> handler = null!;
        handler = frame =>
        {
            if (!ReferenceEquals(Volatile.Read(ref _recorderFrameHandler), handler)) return;
            if (!confirmed)
            {
                if (!frame.IsKeyframe) return;
                try { confirmed = format.TryBind(encoder.TryGetSequenceHeader(), frame.Data.AsSpan(frame.Offset, frame.Length)); }
                catch (Exception ex)
                {
                    encoder.FrameEncoded -= handler;
                    recorder.RejectVideoFormat(ex);
                    return;
                }
                if (!confirmed)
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
            }
            recorder.OnFrame(frame);
        };
        Volatile.Write(ref _recorderFrameHandler, handler);
        _recorderDetached = false;
        encoder.FrameEncoded += handler;
    }

    private void SplitRecordingLocked()
    {
        string? failure = null;
        bool wasSplitting = _splittingRecording;
        _splittingRecording = true;
        try
        {
            StopRecordingLocked(wait: false);
            if (_continuousRecordingRequested && !RecordingStopPending)
            {
                StartRecordingLocked();
                if (_recorder is null && !RecordingStopPending) failure = Loc.Text("кодировщик не готов", "encoder is not ready");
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
        long firstPts = _splittingRecording ? long.MinValue : NowTicks();
        if (RecordingStopPending) return;
        if (_recorder is not null)
        {
            if (_recorderDetached) ReattachRecorderLocked();
            return;
        }
        if (_state == EngineState.Stopped) StartWithFallbackLocked(preserveBuffers: false); // может бросить — наружу, UI покажет
        if (_pipeline.Encoder is not { StreamReady: true } encoder) return;

        var s = ActivePipelineSettings;
        // Места нет — запись не начинаем: файл оборвался бы через пару минут.
        DiskSpace.Require(s.SaveRootPath,
                          Math.Max(DiskSpace.RecordingMinimumBytes, s.BitrateBps / 8 * 120),
                          Loc.Text("записи в файл", "recording"));

        string game = GameDetector.DetectForegroundGame();
        int fps = _bufferFps;
        var format = new RecordingFormat(ContainerCodec(_bufferCodec), _bufferWidth, _bufferHeight, fps);
        var audioTracks = new List<(AudioTrackKind, Saving.Mp4.Mp4AudioFormat)>();
        foreach (var kind in ReplaySaver.TracksFor(s.TrackMode, s.CaptureGameAudio, s.CaptureMicrophone))
            audioTracks.Add((kind, _audio.FormatOf(kind) ??
                throw new InvalidOperationException($"Кодировщик звука {kind} не готов")));

        string file = ReserveFilePath(game, "recording", DateTime.Now);
        ManualRecorder recorder;
        try
        {
            recorder = new ManualRecorder(file, _ => format.Value, audioTracks, 10_000_000L / Math.Max(1, fps))
            {
                FirstAllowedPts = firstPts
            };
        }
        catch
        {
            ReleaseFilePath(file);
            throw;
        }
        recorder.VideoInterrupted += () => OnRecordingInterrupted(recorder);
        recorder.Faulted += _ =>
        {
            // Пользователь мог уже остановить эту запись и начать другую.
            OnRecorderFaulted(recorder);
        };
        // Если стоп произошёл во время создания писателя, он либо увидит
        // этот экземпляр, либо мы увидим его номер до подписки на кадры.
        Interlocked.Exchange(ref _recorder, recorder);
        if (RecordingStopPending)
        {
            _recorder = null;
            try { recorder.Discard(); recorder.Dispose(); }
            finally { ReleaseFilePath(file); }
            return;
        }
        _recorderFormat = format;
        _audio.FrameEncoded += recorder.OnAudio;
        AttachRecorderLocked(recorder, encoder, format);
        // Файл начинается с ключевого кадра, а они идут раз в две секунды. Без
        // просьбы запись теряла до двух секунд в начале: нажал «Запись», а в
        // файле первые мгновения отсутствуют.
        encoder.RequestRecordingKeyframe(firstPts);
        RecordingStartedUtc ??= DateTime.UtcNow;
        _recorderNvencStats = NvencStats.Take();
        if (!_splittingRecording) NotifyObservers(RecordingChanged, send => send(true));
    }

    private void OnRecordingInterrupted(ManualRecorder recorder)
    {
        lock (_lifecycle)
        {
            if (!ReferenceEquals(_recorder, recorder) || !_continuousRecordingRequested) return;
            ReportWarning(Loc.Text(
                "Поток видео прервался. Запись продолжится в новом файле с первого ключевого кадра.",
                "Video interrupted. Recording will resume in a new file from the first keyframe."));
            if (_state == EngineState.Recovering || _recorderDetached)
            {
                // Возобновление выполняет обычный путь восстановления захвата.
                FinishRecordingPartLocked();
            }
            else SplitRecordingLocked();
        }
    }

    private void FinishRecordingPartLocked()
    {
        bool wasSplitting = _splittingRecording;
        _splittingRecording = true;
        try { StopRecordingLocked(wait: false); }
        finally { _splittingRecording = wasSplitting; }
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
    public string? StopRecordingToFile(bool wait = false) => StopRequestedRecording(RequestRecordingStop(), wait);

    internal string? StopRequestedRecording(RecordingStop request, bool wait = false)
    {
        lock (_lifecycle)
        {
            if (request.Revision <= _acceptedStopRevision) return null;
            _acceptedStopRevision = request.Revision;
            bool betweenParts = _recorder == null && _continuousRecordingRequested;
            // Важен даже вызов между двумя сегментами, когда _recorder уже null:
            // recovery не должен после него снова открыть файл.
            _continuousRecordingRequested = false;
            RecordingStartedUtc = null;
            string? file = StopRecordingLocked(wait);
            if (betweenParts) NotifyObservers(RecordingChanged, send => send(false));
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

    /// <summary>Ждём выход AAC каждой выбранной дорожки, включая задержку кодека.</summary>
    private void WaitForAudioUpTo(long ticks, AudioTrackKind[] kinds)
    {
        if (ticks == long.MinValue || kinds.Length == 0) return;
        long deadline = Environment.TickCount64 + 1000;
        while (_audio.IsRunning && !_audio.EncodedThrough(kinds, ticks))
        {
            if (Environment.TickCount64 >= deadline)
            {
                Log.Warn("Audio", $"Не все пакеты {string.Join(", ", kinds)} готовы к {ticks}");
                ReportWarning(Loc.Text(
                    "Кодировщик не успел выдать звук до конца видео. Проверьте последние секунды записи.",
                    "Audio encoding timed out. Check the last seconds of your recording."));
                return;
            }
            Thread.Sleep(10);
        }
    }

    private NvencStats.Snapshot _recorderNvencStats;

    // Время нажатия фиксируем до ожидания очереди команд и блокировки конвейера.
    internal RecordingStop RequestRecordingStop()
    {
        long at = NowTicks();
        long revision = Interlocked.Increment(ref _stopRecordingRevision);
        var recorder = Volatile.Read(ref _recorder);
        if (recorder != null && Volatile.Read(ref _acceptedStopRevision) < revision)
            recorder.LimitVideoThrough(_pipeline.Encoder?.LastQueuedPts ?? long.MinValue, at);
        return new RecordingStop(revision);
    }

    // Both exit and the record button must give the live feeder a chance to deliver
    // the already accepted inputs. Dispose can drain the driver, but not its input queue.
    private void DrainRecording(ManualRecorder recorder)
    {
        if (_recorderDetached || recorder.HasFault || recorder.VideoStalled ||
            _pipeline.Encoder is not { } encoder) return;
        long cutoff = recorder.LimitVideoThrough(encoder.LastQueuedPts, NowTicks());
        if (encoder.WaitForOutputThrough(cutoff)) return;
        Log.Warn("Recorder", $"Кодировщик не подтвердил выдачу видео до {cutoff}");
        ReportWarning(Loc.Text("Кодировщик не успел выдать последние кадры. Проверьте конец записи.",
            "The encoder did not deliver the last frames in time. Check the end of the recording."));
    }

    private string? StopRecordingLocked(bool wait)
    {
        var recorder = _recorder;
        if (recorder is null) return null;
        DrainRecording(recorder);
        _recorder = null;
        _recorderFormat = null;
        Log.Info("Encoder", $"NVENC за запись: {NvencStats.Take().Since(_recorderNvencStats)}");
        // Одно чтение поля вместо двух: параллельный снос обнулял _pipeline.Encoder ровно
        // между проверкой и использованием
        var encoder = _pipeline.Encoder;
        if (encoder is not null && _recorderFrameHandler is { } handler) encoder.FrameEncoded -= handler;
        Volatile.Write(ref _recorderFrameHandler, null);
        _recorderDetached = false;
        // Видео отключено. Звук сводится на 200 мс позже, поэтому от него запись
        // отписывается только когда микшер дойдёт до конца последнего кадра
        recorder.SealVideo();
        bool part = _splittingRecording;
        if (!part) NotifyObservers(RecordingChanged, send => send(false));

        var finish = Task.Run(async () =>
        {
            _saveWorker = this;
            try
            {
                WaitForAudioUpTo(recorder.LastAudioEndTicks, recorder.AudioKinds);
                _audio.FrameEncoded -= recorder.OnAudio;
                var result = recorder.Finish();
                if (result.Status == ManualRecorder.PublicationStatus.Failed)
                {
                    NotifySaveFailed(result.Error ?? Loc.Text("запись не закрылась", "could not finalize the recording"));
                    return;
                }
                string published = result.Files[0];
                _storage.RegisterSaved(published);
                if (result.Status == ManualRecorder.PublicationStatus.Partial)
                {
                    NotifyObservers(RecordingPartiallySaved, send => send(published));
                    ReportWarning(Loc.Text(
                        $"Сохранена часть записи «{Path.GetFileName(published)}» ({result.Seconds} с). {result.Error}",
                        $"Part of “{Path.GetFileName(published)}” was saved ({result.Seconds} s). {result.Error}"));
                }
                else if (part) NotifyObservers(RecordingPartSaved, send => send(published));
                else NotifyObservers(RecordingSaved, send => send(published, Math.Max(result.Seconds, 1)));
            }
            catch (Exception ex)
            {
                Log.Error("Recorder", ex);
                NotifySaveFailed(ex.Message);
            }
            finally
            {
                _saveWorker = null;
                _audio.FrameEncoded -= recorder.OnAudio;
                try
                {
                    recorder.Dispose();
                    // Даже после таймаута Finish запретить обновление и удерживать
                    // резерв имени, пока файловый поток действительно не закрыт.
                    await recorder.WriterExited.ConfigureAwait(false);
                }
                finally { ReleaseFilePath(recorder.ReservedPath); }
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
