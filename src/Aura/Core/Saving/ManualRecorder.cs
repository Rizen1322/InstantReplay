using System.Buffers;
using System.Collections.Concurrent;
using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Saving.Mp4;
using Aura.Core.Storage;

namespace Aura.Core.Saving;

/// <summary>
/// Обычная запись в файл («Начать запись»): подписывается на те же сжатые кадры
/// видео и готовые кадры AAC, что и кольцевой буфер, и пишет их во фрагментированный
/// MP4 на лету. В памяти остаются ограниченная очередь и незавершённый фрагмент.
///
/// ПРАВИЛА, выведенные из разбора «записал 10 минут — файла нет»:
///
/// 1. Ни одной записи на диск в потоках конвейера. Колбэки энкодера и микшера только
///    кладут копию данных в очередь, а файл пишет свой поток. Медленный диск не
///    останавливает ни выдачу кадров энкодером, ни звук.
///
/// 2. Файл фрагментированный (<see cref="FragmentedMp4Writer"/>): каждые две секунды
///    дописывается самодостаточный фрагмент. Упал процесс, пропало питание — файл
///    играется до последнего целого фрагмента. Предела в 4 ГБ, из-за которого
///    раньше запись резалась на части, у такого файла нет.
///
/// 3. Результат ПРОВЕРЯЕТСЯ: «сохранено» показывается только если файл закрыт и не пуст.
/// </summary>
public sealed class ManualRecorder : IDisposable
{
    public enum PublicationStatus { Failed, Partial, Complete }
    public sealed record Result(bool Ok, int Seconds, string? Error, IReadOnlyList<string> Files)
    {
        public PublicationStatus Status => !Ok ? PublicationStatus.Failed :
            Error != null ? PublicationStatus.Partial : PublicationStatus.Complete;
    }

    private const string PartSuffix = ".part";

    /// <summary>
    /// Ёмкость очереди писателя, в элементах. Это около пяти секунд видео и звука:
    /// хватает пережить подвисание диска, но не копить сотни мегабайт.
    /// </summary>
    private const int QueueCapacity = 1024;

    private readonly BlockingCollection<Item> _queue = new(QueueCapacity);
    private readonly Thread _writerThread;
    private readonly Func<byte[], Mp4VideoFormat> _videoFormat;
    private readonly IReadOnlyList<(AudioTrackKind Kind, Mp4AudioFormat Format)> _audio;
    private readonly Func<string, FileStream> _openPart;
    private readonly string _filePath;
    private string _publishedPath;
    private readonly long _frameDurationTicks;

    private long _baseTicks = -1;
    // Конец показа последнего принятого видеокадра (абсолютное время) и граница,
    // после которой звук больше не нужен: видео уже остановлено (см. SealVideo)
    private long _lastVideoEndTicks = long.MinValue;
    private long _audioLimitTicks = long.MaxValue;
    private readonly object _videoSync = new();
    private bool _videoSealed;
    private long _lastAllowedPts = long.MaxValue;
    // Кодировщик может вернуть ключевой кадр предыдущей группы уже после подписки.
    public long FirstAllowedPts { get; init; } = long.MinValue;

    /// <summary>
    /// Закрываем вход в момент команды, оставляя уже принятые кодером кадры.
    /// Новая команда может только сдвинуть границу к началу записи.
    /// </summary>
    public long LimitVideoThrough(long lastQueuedPts, long requestedAt)
    {
        lock (_videoSync)
        {
            _lastAllowedPts = Math.Min(_lastAllowedPts, Math.Min(lastQueuedPts, requestedAt));
            Interlocked.Exchange(ref _audioLimitTicks, Math.Min(requestedAt, Interlocked.Read(ref _audioLimitTicks)));
            return _lastAllowedPts;
        }
    }

    /// <summary>Конец показа последнего видеокадра записи; MinValue — кадров не было.</summary>
    public long LastVideoEndTicks => Interlocked.Read(ref _lastVideoEndTicks);

    // У последней картинки сохраняется полная длительность кадра. Звук
    // заканчивается по нажатию, даже если при 15 FPS кадр виден ещё 66 мс.
    internal long LastAudioEndTicks => Math.Min(LastVideoEndTicks, Interlocked.Read(ref _audioLimitTicks));

    /// <summary>
    /// Видео записи закончилось: звук принимается только до конца последнего кадра.
    ///
    /// ЗАЧЕМ. Микшер сводит звук с отставанием в 200 мс. Раньше на «Стоп» запись
    /// отписывалась от звука сразу вместе с видео, и последние 200 мс звука в файл
    /// не попадали. Теперь видео отключается сразу, звук дожидается конца видео,
    /// а всё, что позже, отбрасывается.
    /// </summary>
    public void SealVideo()
    {
        lock (_videoSync)
        {
            _videoSealed = true;
            Interlocked.Exchange(ref _audioLimitTicks, Math.Min(LastVideoEndTicks, Interlocked.Read(ref _audioLimitTicks)));
        }
    }
    private volatile bool _finished;
    private volatile string? _error;
    private long _droppedFrames, _droppedAudio, _queuedBytes;
    // Ограничиваем именно арендованные массивы, в том числе кадр у писателя.
    private static readonly long QueueBudget = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 128,
        32L << 20, 128L << 20);
    private volatile bool _videoStalled;
    internal bool VideoStalled => _videoStalled;
    internal long QueuedBytes => Interlocked.Read(ref _queuedBytes) + Volatile.Read(ref _bufferedBytes);
    private long _bufferedBytes;
    internal event Action? VideoInterrupted;
    private volatile bool _droppingUntilKeyframe;

    private FileStream? _file;
    private FragmentedMp4Writer? _writer;

    public string FilePath => _publishedPath;
    internal bool HasFault => _error is not null;
    private bool _published;
    private double _publishedSeconds;
    private int _writtenFrames;
    internal string ReservedPath => _filePath;
    internal AudioTrackKind[] AudioKinds => _audio.Select(t => t.Kind).ToArray();
    private readonly TaskCompletionSource _writerExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task WriterExited => _writerExited.Task;

    /// <summary>
    /// Запись оборвалась сама (кончилось место, отказ диска). Приходит из потока
    /// пула один раз: движок по нему останавливает запись, чтобы кнопка не
    /// показывала «идёт запись», когда в файл уже ничего не пишется.
    /// </summary>
    public event Action<string>? Faulted;

    public DateTime StartedAt { get; } = DateTime.Now;

    public System.Diagnostics.Stopwatch Elapsed { get; } = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Файл теперь один при любой длине записи.</summary>
    public int PartCount => 1;

    /// <param name="videoFormat">Описание видеодорожки по первому ключевому кадру.</param>
    /// <param name="audio">Дорожки звука, которые кладём в файл, по порядку.</param>
    public ManualRecorder(string filePath, Func<byte[], Mp4VideoFormat> videoFormat,
        IReadOnlyList<(AudioTrackKind Kind, Mp4AudioFormat Format)> audio, long frameDurationTicks)
        : this(filePath, videoFormat, audio, frameDurationTicks, path =>
            new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 20))
    {
    }

    internal ManualRecorder(string filePath, Func<byte[], Mp4VideoFormat> videoFormat,
        IReadOnlyList<(AudioTrackKind Kind, Mp4AudioFormat Format)> audio, long frameDurationTicks,
        Func<string, FileStream> openPart)
    {
        _openPart = openPart;
        _filePath = filePath;
        _publishedPath = filePath;
        _videoFormat = videoFormat;
        _audio = audio;
        _frameDurationTicks = frameDurationTicks;

        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "ManualRecorder.Writer",
            // Ниже конвейера: писать файл важно, но не ценой кадров.
            Priority = ThreadPriority.BelowNormal
        };
        _writerThread.Start();
        Log.Info("Recorder", $"Запись в файл начата: {filePath}");
    }

    /// <summary>
    /// Конвейер пересобран, кадры пойдут от нового энкодера. До его первого
    /// ключевого кадра ничего не пишем: промежуточные кадры ссылаются на кадры,
    /// которых в файле нет. Пока идёт пересборка, последний кадр просто держится
    /// на экране, звук пишется без разрыва.
    /// </summary>
    public void ResumeAfterGap() => _droppingUntilKeyframe = true;

    internal void RejectVideoFormat(Exception error) =>
        Fail($"не удалось получить параметры видео для записи ({error.Message})");

    // ---------------- Приём данных из конвейера (только очередь) ----------------

    public void OnFrame(EncodedFrame f)
    {
        lock (_videoSync)
        {
            if (_videoSealed || _finished || _videoStalled || _error is not null) return;
            if (f.PtsTicks > _lastAllowedPts)
            {
                // В порядке декодирования следующие B-кадры могут зависеть от
                // этой опоры даже при более раннем PTS. Отсекаем весь хвост.
                SealVideo();
                return;
            }
            AcceptFrame(f);
        }
    }

    private void AcceptFrame(EncodedFrame f)
    {

        if (Volatile.Read(ref _baseTicks) < 0)
        {
            // Ждём первый keyframe: с него начинается и файл, и отсчёт времени.
            // Отсчёт — от момента ПОКАЗА кадра, а не декодирования: писатель
            // начинает показ видео с первого кадра (edts), и звук должен ложиться
            // на ту же шкалу. От DTS звук с B-кадрами шёл бы раньше картинки на
            // их задержку.
            if (!f.IsKeyframe || f.PtsTicks < FirstAllowedPts) return;
            Volatile.Write(ref _baseTicks, f.PtsTicks);
        }

        // Потеряв кадр, пропускаем остаток группы до следующего ключевого: кадры
        // между ключевыми описаны разницей с предыдущими, и без пропущенного плеер
        // показывал бы рассыпающуюся картинку две секунды.
        if (_droppingUntilKeyframe)
        {
            if (!f.IsKeyframe)
            {
                Interlocked.Increment(ref _droppedFrames);
                return;
            }
            _droppingUntilKeyframe = false;
        }

        // Буфер кадра живёт только на время события энкодера — копируем себе.
        var copy = ArrayPool<byte>.Shared.Rent(f.Length);
        Buffer.BlockCopy(f.Data, f.Offset, copy, 0, f.Length);
        if (!Enqueue(new Item(copy, f.Length, f.PtsTicks - _baseTicks, f.Dts - _baseTicks, -1, f.IsKeyframe)))
        {
            _droppingUntilKeyframe = true;
            return;
        }

        long end = f.PtsTicks + Math.Max(0, f.DurationTicks);
        if (end > LastVideoEndTicks) Interlocked.Exchange(ref _lastVideoEndTicks, end);
    }

    public void OnAudio(AudioTrackKind kind, ReadOnlySpan<byte> frame, long ptsTicks)
    {
        if (_finished || _videoStalled || _error is not null) return;
        long baseTicks = Volatile.Read(ref _baseTicks);
        if (baseTicks < 0) return;             // видео ещё не началось — звуку не от чего считать
        if (ptsTicks >= Interlocked.Read(ref _audioLimitTicks)) return;   // видео уже кончилось

        int track = -1;
        for (int i = 0; i < _audio.Count; i++)
            if (_audio[i].Kind == kind) { track = i; break; }
        if (track < 0) return;

        var copy = ArrayPool<byte>.Shared.Rent(frame.Length);
        frame.CopyTo(copy);
        Enqueue(new Item(copy, frame.Length, ptsTicks - baseTicks, 0, track, false));
    }

    private bool Enqueue(Item item, int timeoutMs = 0)
    {
        // В колбэке не ждём вообще: подвесить поток энкодера или микшера из-за
        // медленного диска — ровно та беда, от которой мы уходим.
        //
        // TryAdd ОБЯЗАН быть под try: между проверкой IsAddingCompleted и самим
        // вызовом писатель успевает выполнить CompleteAdding, и тогда TryAdd бросает.
        bool queued = false;
        long bytes = Interlocked.Add(ref _queuedBytes, item.Buffer.Length);
        try
        {
            queued = bytes <= QueueBudget && !_queue.IsAddingCompleted && _queue.TryAdd(item, timeoutMs);
        }
        catch (InvalidOperationException) when (_finished)
        {
            // Очередь закрыли прямо сейчас — записывать больше некуда, и это норма
        }

        if (queued) return true;

        Return(item);
        if (_finished) return false;
        long lost = item.Stream < 0 ? Interlocked.Increment(ref _droppedFrames) : Interlocked.Increment(ref _droppedAudio);
        if (lost is 1 or 100 or 1000)
            Log.Warn("Recorder", $"Очередь заполнена ({bytes >> 20} МиБ), пропущено: {LossReport}");
        return false;
    }

    private string? LossReport => _droppedFrames == 0 && _droppedAudio == 0 ? null :
        $"Потери при записи: видеокадров — {Interlocked.Read(ref _droppedFrames)}, пакетов AAC — {Interlocked.Read(ref _droppedAudio)}";

    private void Return(Item item)
    {
        Interlocked.Add(ref _queuedBytes, -item.Buffer.Length);
        ArrayPool<byte>.Shared.Return(item.Buffer);
    }

    // ---------------- Поток писателя ----------------

    private void WriterLoop()
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                try
                {
                    if (_error is null && !_videoStalled)
                    {
                        Write(item);
                        Volatile.Write(ref _bufferedBytes, _writer?.BufferedBytes ?? 0);
                        if (_writer is { VideoStalled: true })
                        {
                            _videoStalled = true;
                            Log.Warn("Recorder", "Нет новых кадров видео, часть завершится на последнем кадре");
                            QueueNotification(VideoInterrupted, notify => notify());
                        }
                        CheckFreeSpace();
                    }
                }
                catch (IOException ex) when (ReplaySaver.DiskFull(ex))
                {
                    Fail("на диске закончилось место — запись остановлена");
                    Log.Error("Recorder", ex);
                }
                catch (Exception ex)
                {
                    Fail(ex.Message);
                    Log.Error("Recorder", ex);
                }
                finally { Return(item); }
            }
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            Log.Error("Recorder", ex);
        }
        finally
        {
            try { Close(); }
            catch (Exception ex) { Fail(ex.Message); Log.Error("Recorder", ex); }
            finally
            {
                Volatile.Write(ref _bufferedBytes, 0);
                _writerExited.TrySetResult();
            }
        }
    }

    private long _nextSpaceCheck;

    /// <summary>
    /// Раз в 5 секунд смотрим, сколько осталось на диске. Кончается: запись
    /// останавливается сама, пока в запасе ещё 256 МБ. Раньше она шла до полного
    /// нуля, и вместе с ней на том же диске падали игра, браузер и сама система.
    /// </summary>
    private void CheckFreeSpace()
    {
        long now = Environment.TickCount64;
        if (now < _nextSpaceCheck) return;
        _nextSpaceCheck = now + 5000;
        if (DiskSpace.FreeBytes(_filePath) is long free && free < DiskSpace.SafetyMarginBytes)
        {
            Log.Warn("Recorder", $"На диске осталось {free >> 20} МБ, запись остановлена");
            Fail("на диске почти не осталось места, запись остановлена");
        }
    }

    private void Write(Item item)
    {
        var data = item.Buffer.AsSpan(0, item.Length);
        if (item.Stream < 0)
        {
            if (_writer is null)
            {
                // Файл создаём на первом ключевом кадре: к нему энкодер уже отдал
                // заголовки кодека, из которых собирается описание дорожки.
                if (!item.Keyframe) return;
                Open(data.ToArray());
            }
            _writer!.WriteVideo(data, item.Pts, item.Dts, item.Keyframe);
            _writtenFrames++;
        }
        else
        {
            _writer?.WriteAudio(item.Stream, data, item.Pts);
        }
    }

    private void Open(byte[] keyframe)
    {
        Mp4VideoFormat format = _videoFormat(keyframe);
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        _file = _openPart(_filePath + PartSuffix);
        _writer = new FragmentedMp4Writer(_file, format, _audio.Select(a => a.Format).ToList());
        Log.Info("Recorder", $"Контейнер: фрагментированный MP4, {format.Codec} {format.Width}x{format.Height}, " +
                             $"дорожек звука {_audio.Count}");
    }

    /// <summary>Дописать хвост, закрыть файл и опубликовать его под настоящим именем.</summary>
    private void Close()
    {
        var writer = _writer;
        var file = _file;
        _writer = null;
        _file = null;
        if (file is null) return;
        try
        {
            if (writer is not null && !_discard) FinalizeContainer(writer, file);
        }
        finally
        {
            // Ошибка сброса одного ресурса не должна оставить открытым другой.
            CloseResource(writer, "контейнер");
            CloseResource(file, "файл");
        }

        string part = _filePath + PartSuffix;
        if (_discard || writer?.HasCompleteVideoFragment != true)
        {
            if (!_discard) Fail("нет ни одного целого видеофрагмента");
            try
            {
                File.Delete(part);
                if (_discard) Log.Info("Recorder", $"Запись выброшена без сохранения: {Path.GetFileName(_filePath)}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                string message = $"Не удалось удалить временный файл «{part}»: {ex.Message}";
                Log.Warn("Recorder", message);
                Fail(message);
            }
            return;
        }

        PublishRecording(part);
    }

    private void CloseResource(IDisposable? resource, string name)
    {
        try { resource?.Dispose(); }
        catch (Exception ex)
        {
            _partial ??= $"не удалось закрыть {name}: {ex.Message}";
            Log.Error("Recorder", $"Не удалось закрыть {name} записи: {ex}");
        }
    }

    private void FinalizeContainer(FragmentedMp4Writer writer, FileStream file)
    {
        try
        {
            long end = LastAudioEndTicks;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            writer.Finish(_frameDurationTicks, end == long.MinValue ? null : end - _baseTicks);
            long finishMs = clock.ElapsedMilliseconds;
            file.Flush(flushToDisk: true);
            Log.Info("Recorder", $"Завершение MP4 {finishMs} мс, сброс {clock.ElapsedMilliseconds - finishMs} мс");
        }
        catch (Exception ex)
        {
            // Проверяем уцелевшие фрагменты с диска после закрытия, сохраняя исходную причину.
            Log.Error("Recorder", $"Хвост записи не дописался: {ex.Message}");
            _partial = $"конец записи не дописался ({ex.Message}), сохранено то, что успело";
        }
    }

    private void PublishRecording(string part)
    {
        try
        {
            Mp4Recording recording;
            try { recording = Mp4Recording.Inspect(part); }
            catch (Exception ex)
            {
                Log.Error("Recorder", ex);
                Fail($"не удалось проверить структуру MP4 ({ex.Message}), временный файл оставлен: «{part}»");
                return;
            }

            _publishedSeconds = recording.Video.End;
            try
            {
                double soundEnd = (LastAudioEndTicks - _baseTicks) / (double)TimeSpan.TicksPerSecond;
                recording.Require((LastVideoEndTicks - _baseTicks) / (double)TimeSpan.TicksPerSecond,
                    _audio.Count, _writtenFrames, Enumerable.Repeat(new PresentationInterval(0, soundEnd), _audio.Count).ToArray());
            }
            catch (InvalidDataException ex)
            {
                _partial ??= ex.Message;
                Log.Warn("Recorder", $"Неполная запись: {ex.Message}");
            }
            _publishedPath = FileNaming.Exists(_filePath)
                ? FileNaming.NextAvailablePath(_filePath)
                : _filePath;
            File.Move(part, _publishedPath);
            _published = true;
            Log.Info("Recorder", $"Файл закрыт: {Path.GetFileName(_publishedPath)}, {_publishedSeconds:F1} с");
        }
        catch (Exception ex)
        {
            _publishedPath = _filePath + PartSuffix;
            Fail($"запись сохранена как «{_publishedPath}», переименовать не удалось: {ex.Message}");
        }
    }

    private volatile string? _partial;

    private void Fail(string message)
    {
        if (_error is not null) return;
        _error = message;
        if (!_finished) QueueNotification(Faulted, notify => notify(message));
    }

    private static void QueueNotification<T>(T? handlers, Action<T> invoke) where T : Delegate
    {
        if (handlers is null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            foreach (var handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { invoke(handler); }
                catch (Exception ex) { Log.Warn("Recorder", $"Ошибка обработчика состояния записи: {ex.Message}"); }
            }
        });
    }

    private volatile bool _discard;

    /// <summary>
    /// Остановить запись без сохранения и удалить файл. Для выхода ради
    /// обновления: человек сам нажал «Обновить» и знает, что запись оборвётся.
    /// </summary>
    public void Discard()
    {
        if (_finished) return;
        _discard = true;
        _finished = true;
        _queue.CompleteAdding();
        if (!_writerThread.Join(TimeSpan.FromSeconds(10)))
            Log.Warn("Recorder", $"Удаление временной записи ещё не завершено: {_filePath + PartSuffix}");
    }

    public Result Finish()
    {
        if (_finished) return PublicationResult();
        _finished = true;

        _queue.CompleteAdding();
        if (!_writerThread.Join(TimeSpan.FromSeconds(60)))
        {
            Fail("писатель не закончил за 60 секунд");
            return new Result(false, Seconds, _error, []);
        }

        var result = PublicationResult();
        int seconds = result.Seconds;
        if (result.Ok)
            Log.Info("Recorder", $"Запись завершена: {FilePath} ({seconds} сек)");
        else
            Log.Error("Recorder", $"Запись завершилась с ошибкой ({result.Error}): {FilePath}");
        return result;
    }

    private Result PublicationResult()
    {
        bool published = _published && File.Exists(FilePath);
        return new Result(published, Seconds, _error ?? LossReport ?? _partial ?? (published ? null : "запись не содержит видео"),
                          published ? [FilePath] : []);
    }

    private int Seconds => _published ? (int)Math.Round(_publishedSeconds) : 0;

    public void Dispose()
    {
        Finish();
        // Писатель, не успевший за минуту, ещё читает очередь — освобождать её под ним нельзя.
        if (!_writerThread.IsAlive) _queue.Dispose();
    }

    private readonly struct Item(byte[] buffer, int length, long pts, long dts, int stream, bool keyframe)
    {
        public readonly byte[] Buffer = buffer;
        public readonly int Length = length;
        public readonly long Pts = pts;
        public readonly long Dts = dts;
        public readonly int Stream = stream;
        public readonly bool Keyframe = keyframe;
    }
}
