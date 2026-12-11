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
/// MP4 на лету. RAM не расходуется — данные сразу уходят на диск.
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
    public sealed record Result(bool Ok, int Seconds, string? Error, IReadOnlyList<string> Files);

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

    /// <summary>Конец показа последнего видеокадра записи; MinValue — кадров не было.</summary>
    public long LastVideoEndTicks => Interlocked.Read(ref _lastVideoEndTicks);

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
            Interlocked.Exchange(ref _audioLimitTicks, LastVideoEndTicks);
        }
    }
    private volatile bool _finished;
    private volatile string? _error;
    private long _droppedFrames, _droppedAudio, _queuedBytes;
    // Ограничиваем именно арендованные массивы, в том числе кадр у писателя.
    private static readonly long QueueBudget = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 128,
        32L << 20, 128L << 20);
    internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);
    private volatile bool _droppingUntilKeyframe;

    private FileStream? _file;
    private FragmentedMp4Writer? _writer;

    public string FilePath => _publishedPath;
    internal bool HasFault => _error is not null;
    private bool _published;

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

    // ---------------- Приём данных из конвейера (только очередь) ----------------

    public void OnFrame(EncodedFrame f)
    {
        lock (_videoSync)
        {
            if (_videoSealed || _finished || _error is not null) return;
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
            if (!f.IsKeyframe) return;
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
        if (_finished || _error is not null) return;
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
        catch (InvalidOperationException)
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
                    if (_error is null)
                    {
                        Write(item);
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
            Close();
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
        if (writer is null) { file.Dispose(); return; }

        if (_discard)
        {
            // Запись выбрасывается (выход ради обновления): не дописываем и не
            // публикуем, недописанный файл просто удаляется
            try { writer.Dispose(); } catch { }
            file.Dispose();
            try { File.Delete(_filePath + PartSuffix); } catch { }
            Log.Info("Recorder", $"Запись выброшена без сохранения: {Path.GetFileName(_filePath)}");
            return;
        }

        bool closed = false;
        long bytes = 0;
        try
        {
            long end = LastVideoEndTicks;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            writer.Finish(_frameDurationTicks, end == long.MinValue ? null : end - _baseTicks);
            long finishMs = clock.ElapsedMilliseconds;
            file.Flush(flushToDisk: true);
            Log.Info("Recorder", $"Завершение MP4 {finishMs} мс, сброс {clock.ElapsedMilliseconds - finishMs} мс");
            bytes = file.Length;
            closed = true;
        }
        catch (Exception ex)
        {
            // Фрагменты, которые уже на диске, играются и без хвоста: файл оставляем.
            // Но это не обычный успех: человек узнаёт, что конец записи потерян.
            Log.Error("Recorder", $"Хвост записи не дописался: {ex.Message}");
            _partial = $"конец записи не дописался ({ex.Message}), сохранено то, что успело";
            try { bytes = file.Length; } catch { }
        }
        finally
        {
            writer.Dispose();
            try { file.Dispose(); }
            catch (Exception ex)
            {
                closed = false;
                _partial ??= $"не удалось закрыть запись: {ex.Message}";
                Log.Error("Recorder", ex);
            }
        }

        if (!writer.HasCompleteVideoFragment)
        {
            Fail("нет ни одного целого видеофрагмента");
            try { File.Delete(_filePath + PartSuffix); } catch { }
            return;
        }

        try
        {
            string part = _filePath + PartSuffix;
            if (!HasPlayableLayout(part))
            {
                Fail($"не удалось восстановить структуру MP4; временный файл оставлен: «{part}»");
                return;
            }

            // Проверяем только готовые файлы: NextAvailablePath считает занятым и
            // имя с «.part», то есть наш собственный недописанный файл.
            _publishedPath = File.Exists(_filePath)
                ? FileNaming.NextAvailablePath(_filePath, candidate => File.Exists(candidate))
                : _filePath;
            File.Move(part, _publishedPath);
            _published = true;
            Log.Info("Recorder", $"Файл закрыт{(closed ? "" : " без хвоста")}: {Path.GetFileName(_publishedPath)}, " +
                                 $"{bytes / (1024 * 1024)} МБ");
        }
        catch (Exception ex)
        {
            _publishedPath = _filePath + PartSuffix;
            Fail($"запись сохранена как «{_publishedPath}», переименовать не удалось: {ex.Message}");
        }
    }

    private static bool HasPlayableLayout(string part)
    {
        try
        {
            if (!Mp4Defragment.IsFragmented(part)) return Mp4Defragment.IsCompleteProgressive(part);
            using var stream = File.OpenRead(part);
            return Mp4Defragment.CompletePrefix(stream).Fragments > 0;
        }
        catch (Exception ex)
        {
            Log.Warn("Recorder", $"Не удалось проверить сохранённые фрагменты: {ex.Message}");
            return false;
        }
    }

    /// <summary>Файл опубликован, но не целиком: пояснение для человека.</summary>
    private volatile string? _partial;

    private void Fail(string message)
    {
        if (_error is not null) return;
        _error = message;
        if (!_finished)
        {
            var handler = Faulted;
            if (handler is not null) ThreadPool.QueueUserWorkItem(_ => handler(message));
        }
    }

    // ---------------- Завершение ----------------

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
        _writerThread.Join(TimeSpan.FromSeconds(10));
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
        return new Result(published, Seconds, _error ?? _partial ?? LossReport ?? (published ? null : "запись не содержит видео"),
                          published ? [FilePath] : []);
    }

    private int Seconds => _baseTicks < 0 || LastVideoEndTicks == long.MinValue ? 0 :
        (int)Math.Round(TimeSpan.FromTicks(Math.Max(0, LastVideoEndTicks - _baseTicks)).TotalSeconds);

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
