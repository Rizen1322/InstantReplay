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
/// Часть <see cref="ReplayEngine"/>. Диагностика: поминутная сводка конвейера, память процесса, посекундная
/// диагностика провалов и вотчдог тишины захвата. Всё здесь только ЧИТАЕТ состояние
/// конвейера — кроме вотчдога и пробы, которые при доказанном голодании захвата
/// сами запускают пересборку через OnCaptureFailed.
///
/// Движок разнесён по файлам по смыслу, без изменения поведения: те же поля, те же
/// замки, те же методы. Раньше это был один файл на 2200 строк, где сохранение,
/// диагностика и восстановление захвата шли вперемешку.
/// </summary>
public sealed partial class ReplayEngine
{
    private readonly object _statsSync = new();
    private long _lastNoSlot;
    private long _lastLate;
    private CaptureActivity? _lastActivity;

    // Раз в минуту — здоровье конвейера в лог: по этим цифрам видно, ГДЕ теряются
    // кадры (дропы очереди = не успевает энкодер; низкий submit = не успевает захват).
    private System.Threading.Timer? _statsTimer;
    private long _lastSkippedBeforeConvert;
    private long _lastSkippedSameSlot;
    private long _lastSubmitted, _lastEncoded, _lastDropped, _lastDiscardedDuplicates,
                 _lastSuppressedDuplicates, _lastDuplicated, _lastReceived, _lastAccepted;
    private long _lastRequests, _lastPacerBlocked;
    private long _lastProcessed;

    private void StartStatsTimer()
    {
        _lastSubmitted = _lastEncoded = _lastDropped = _lastDiscardedDuplicates =
            _lastSuppressedDuplicates = _lastDuplicated = _lastReceived = _lastAccepted = 0;
        _lastRequests = _lastPacerBlocked = _lastSkippedBeforeConvert = _lastSkippedSameSlot = 0;
        _lastNoSlot = _lastLate = _lastProcessed = 0;
        _lastActivity = null;
        _statsWindowStart = DateTime.UtcNow;
        // Счётчики загрузки GPU заводим сразу: первое значение появится к первой минуте
        // Не смешиваем разные адаптеры или интервал с остановленным захватом.
        var load = _pipeline.Capture is { } source && VideoEncoder.AdapterLuidOf(source.D3DDevice) is long luid
            ? new Hardware.GpuEngineLoad(luid) : null;
        lock (_statsSync)
        {
            _gpuLoad?.Dispose();
            _gpuLoad = load;
        }
        _statsTimer?.Dispose();
        _statsTimer = new System.Threading.Timer(_ => { Capture.ProcessQos.Ensure(); DumpStats("за минуту"); },
            null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private DateTime _statsWindowStart = DateTime.UtcNow;

    /// <summary>
    /// Счётчики конвейера с прошлой выгрузки в лог. Зовётся раз в минуту, а ещё
    /// при сохранении повтора и остановке буфера: короткие сеансы (записал 20 секунд,
    /// сохранил, выключил) до минутного тика не доживали, и разбирать провал fps
    /// было не по чему.
    /// </summary>
    private Aura.Core.Hardware.GpuEngineLoad? _gpuLoad;

    private static bool _hagsAdvised;
    private static bool? _hags;

    // Показания 3D охватывают весь адаптер. Имя процесса и причина задержки неизвестны.
    private void AdviseHagsIfStarved(FreezeStats freezes, (double? Graphics, double? Encode)? gpu)
    {
        if (_hagsAdvised || gpu?.Graphics is not double graphics || graphics < 85 || freezes.Over100 < 10) return;
        _hags ??= Aura.Core.Hardware.GpuScheduling.HagsEnabled();
        if (_hags != true) return;
        _hagsAdvised = true;
        Log.Warn("Engine", $"Загрузка 3D на адаптере захвата {graphics:F0}%, пауз дольше 100 мс за окно {freezes.Over100}. " +
                           "Включён HAGS. Проверьте очередь, копирование и ожидание кодировщика.");
        // Только в лог: всплывающий совет в игре мешал больше, чем помогал
    }

    /// <summary>
    /// Pull за окно: кандидатов пришло, сколько тики взяли свежими, сколько кадров
    /// перекрыто следующими до тика, сколько слотов закрыто повтором и сколько пропущено.
    /// </summary>
    private static string PullWindowSummary(Encoding.VideoEncoder enc)
    {
        long candidates = Interlocked.Exchange(ref enc.PullCandidatesWindow, 0);
        long fresh = Interlocked.Exchange(ref enc.PullFreshWindow, 0);
        long repeats = Interlocked.Exchange(ref enc.PullRepeatWindow, 0);
        long skipped = Interlocked.Exchange(ref enc.PullSkippedWindow, 0);
        long streak = Interlocked.Exchange(ref enc.PullMaxRepeatStreak, 0);
        long age = Interlocked.Exchange(ref enc.PullMaxSlotAgeTicks, 0);
        return $"; pull: кандидатов {candidates}, свежих {fresh}, перекрыто {Math.Max(0, candidates - fresh)}, " +
               $"повторов {repeats}, пропущено слотов {skipped}, повторов подряд до {streak}, " +
               $"возраст кадра до {age / 10_000.0:F0} мс";
    }

    private void DumpStats(string label)
    {
        lock (_statsSync)
        {
            DumpStatsCore(label);
        }
    }

    private void DumpStatsCore(string label)
    {
        ExpireRescued(force: false);
        var enc = _pipeline.Encoder;
        var cap = _pipeline.Capture;
        if (enc is null || State == EngineState.Stopped) return;

        long skipped = Interlocked.Read(ref enc.FramesSkippedBeforeConvert);
        long sameSlot = Interlocked.Read(ref enc.FramesSkippedSameSlot);
        long s = enc.FramesSubmitted, e = enc.FramesEncoded,
             d = enc.FramesDroppedRealQueue,
             discardedDuplicates = enc.FramesDiscardedDuplicates,
             suppressedDuplicates = enc.FramesSuppressedDuplicates,
             dup = enc.FramesDuplicated;
        long req = enc.InputRequests, blocked = enc.PacerBlocked;
        long rcv = cap?.FramesReceived ?? 0, acc = cap?.FramesAccepted ?? 0;
        // Момент снятия счётчиков. Окно следующей выгрузки начинается ровно отсюда:
        // раньше начало ставилось в конце метода, после раскладки памяти, а она
        // под тяжёлой игрой однажды шла 45 секунд. Следующая строка тогда делила
        // счётчики за минуту на 3 секунды и показывала «800 кадров в секунду».
        DateTime snapshotAt = DateTime.UtcNow;
        double seconds = Math.Max((snapshotAt - _statsWindowStart).TotalSeconds, 0.001);
        if (seconds < 2) return; // только что выгружали — нечего показывать

        // fps по каждой стадии: сразу видно, кто именно не дотягивает до настроенного.
        long processed = Interlocked.Read(ref _pipeline.FramesProcessed);
        string captureName = _captureBackend switch
        {
            CaptureBackend.Wgc => "WGC",
            CaptureBackend.DesktopDuplication => cap is RemoteDesktopDuplicationSource ? "DDA-host" : "DDA",
            _ => _captureBackend.ToString()
        };
        var activity = cap?.Activity ?? default;
        var activityWindow = _lastActivity is { } previous ? activity.Since(previous) : activity;
        _lastActivity = activity;
        long peakInFlight = Interlocked.Exchange(ref enc.MaxInFlight, 0);
        string encoder = enc.SessionInfo?.Label ?? enc.EncoderName;
        Log.Info("Engine", $"Конвейер {label} ({seconds:F0} с): {captureName} {rcv - _lastReceived}/{acc - _lastAccepted} " +
            $"(получено/принято), захвачено {s - _lastSubmitted}, " +
            $"дубликатов {dup - _lastDuplicated}, закодировано {e - _lastEncoded}, " +
            $"дропнуто реальных {d - _lastDropped}, убрано старых дублей " +
            $"{discardedDuplicates - _lastDiscardedDuplicates}, подавлено дублей " +
            $"{suppressedDuplicates - _lastSuppressedDuplicates} " +
            $"(буфер {(int)BufferedDuration.TotalSeconds} сек) | " +
            $"fps: {captureName} {(rcv - _lastReceived) / seconds:F1}, подано {(s - _lastSubmitted + dup - _lastDuplicated) / seconds:F1}, " +
            $"закодировано {(e - _lastEncoded) / seconds:F1}, обработано {(processed - _lastProcessed) / seconds:F1}, запросов входа {(req - _lastRequests) / seconds:F1}" +
            $", {encoder}, кадров в работе за интервал до {peakInFlight}" +
            (activityWindow.Details is { Length: > 0 } details ? " " + details : "") +
            (blocked > _lastPacerBlocked ? $"; пейсер молчал {blocked - _lastPacerBlocked} раз (давление очереди)" : "") +
            (skipped > _lastSkippedBeforeConvert
                ? $"; не преобразовано на забитой очереди {skipped - _lastSkippedBeforeConvert}"
                : "") +
            (sameSlot > _lastSkippedSameSlot
                ? $"; лишних кадров в том же слоте {sameSlot - _lastSkippedSameSlot}"
                : "") +
            (Interlocked.Exchange(ref enc.MaxPtsLeadTicks, long.MinValue) is long maxLead && maxLead != long.MinValue
                ? $"; время кадра от захвата {Interlocked.Exchange(ref enc.MinPtsLeadTicks, long.MaxValue) / 10_000.0:+0.0;-0.0}..{maxLead / 10_000.0:+0.0;-0.0} мс"
                : "") +
            (enc.FramesDroppedLate > _lastLate
                ? $"; опоздавших за повторы кадров {enc.FramesDroppedLate - _lastLate}"
                : "") +
            (enc.FramesDroppedNoSlot > _lastNoSlot
                ? $"; нет свободной текстуры пула {enc.FramesDroppedNoSlot - _lastNoSlot} раз"
                : "") +
            (Encoding.PullPacing.Enabled ? PullWindowSummary(enc) : ""));
        _lastNoSlot = enc.FramesDroppedNoSlot;
        _lastLate = enc.FramesDroppedLate;

        // Превышение бюджета DXGI повышает риск вытеснения. Этого счётчика
        // недостаточно, чтобы подтвердить причину пропуска кадров.
        if (cap is not null && GpuInfo.Usage(cap.D3DDevice) is { } vram)
        {
            string verdict = vram.UsedMb > vram.BudgetMb ? " — БЮДЖЕТ ПРЕВЫШЕН" : "";
            Log.Info("Engine", $"Видеопамять процесса Aura: занято {vram.UsedMb} из {vram.BudgetMb} МБ бюджета{verdict}");

        }

        // Где именно уходит бюджет кадра (16.7 мс при 60 fps)
        // NVENC: сколько длится отправка кадра и путь до готового выхода, и самый
        // долгий стоп-кадр за минуту. Ноль ошибок в логе ничего не говорит о
        // плавности; эти цифры говорят.
        var submitLatency = enc.TakeSubmitLatency();
        var encodeLatency = enc.TakeEncodeLatency();
        var freezes = enc.TakeFreezeMinute();
        var queue = enc.TakeQueueMinute();
        // Счётчик меряет между двумя замерами: при первом создании значения ещё нет
        var gpuLoad = _gpuLoad?.Sample();
        static string Percent(double? value) => Hardware.GpuEngineLoad.PercentOrUnknown(value);
        Log.Info("Engine", $"Плавность: {freezes}; очередь энкодера до {queue.MaxDepth} кадров, самый старый ждал {queue.MaxAgeMs:F0} мс" +
                           $"; адаптер захвата, все процессы: 3D {Percent(gpuLoad?.Graphics)}, Video Encode {Percent(gpuLoad?.Encode)}");
        AdviseHagsIfStarved(freezes, gpuLoad);
        if (submitLatency.Count > 0)
            Log.Info("Engine", $"{encoder}, отправка кадра {submitLatency}, до выхода {encodeLatency}" +
                               (enc.NvencLoadLevel is { Length: > 0 } level ? $"; ступень «{level}»" : ""));

        if (enc.TakeNvencCallTimes() is { } calls && (calls.Copy.Count > 0 || calls.Map.Count > 0))
            Log.Info("Engine", $"NVENC на CPU, ожидание замка устройства {calls.DeviceWait}, " +
                               $"CopyResource {calls.Copy}, nvEncMapInputResource {calls.Map}, " +
                               $"nvEncEncodePicture {calls.Picture}");

        string probe = Diagnostics.PipelineProbe.TakeReport();
        if (probe.Length > 0) Log.Info("Engine", probe);

        string gpu = _pipeline.GpuTimer?.TakeReport() ?? "";
        if (gpu.Length > 0) Log.Info("Engine", gpu);

        LogMemory();

        _lastSubmitted = s; _lastEncoded = e; _lastDropped = d;
        _lastProcessed = processed;
        _lastSkippedBeforeConvert = skipped;
        _lastSkippedSameSlot = sameSlot;
        _lastDiscardedDuplicates = discardedDuplicates;
        _lastSuppressedDuplicates = suppressedDuplicates;
        _lastDuplicated = dup;
        _lastReceived = rcv; _lastAccepted = acc;
        _lastRequests = req; _lastPacerBlocked = blocked;
        _statsWindowStart = snapshotAt;
    }

    /// <summary>
    /// Закрыть PDH-запросы диагностики. Каждый PdhOpenQueryW держит объект ядра до
    /// PdhCloseQuery, а живут эти поля столько же, сколько движок: без Dispose
    /// дескрипторы висели до конца процесса. Зовётся из Dispose, когда таймеры уже
    /// остановлены, поэтому гонки с DumpStats и сторожем нет. Повторный вызов
    /// безопасен: поля обнуляются и пересоздадутся лениво, если понадобятся снова.
    /// </summary>
    private void DisposeDiagnostics()
    {
        try { _gpuLoad?.Dispose(); } catch { }
        _gpuLoad = null;
        try { _wdOurGpu?.Dispose(); } catch { }
        _wdOurGpu = null;
        try { _wdAllGraphics?.Dispose(); } catch { }
        _wdAllGraphics = null;
        _wdSilentOurGpu = _wdSilentGraphics = -1;
    }

    /// <summary>
    /// Вернуть память системе после остановки.
    ///
    /// Пока идёт запись, включён SustainedLowLatency — сборщик избегает блокирующих
    /// сборок второго поколения, чтобы не давать пауз в конвейере. Плата за это:
    /// массивы кадров (каждый крупнее порога больших объектов) освобождаются, но
    /// куча под них не сжимается и системе не возвращается — процесс продолжает
    /// занимать гигабайты уже после выключения буфера.
    ///
    /// После остановки торопиться некуда: сжимаем кучу больших объектов один раз.
    /// В фоне, потому что на многогигабайтной куче это заметная пауза, а зовут нас
    /// из потока интерфейса.
    /// </summary>
    private static void ReleaseMemory() => Task.Run(() =>
    {
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            using var self = System.Diagnostics.Process.GetCurrentProcess();
            long gcCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
            long priv = self.PrivateMemorySize64;
            static string Mb(long b) => $"{b / (1024 * 1024)} МБ";
            Log.Info("Engine", $"Память возвращена: живых объектов {Mb(GC.GetTotalMemory(false))}, " +
                               $"коммит сборщика {Mb(gcCommitted)}, нативная ~{Mb(Math.Max(0, priv - gcCommitted))}, " +
                               $"частная всего {Mb(priv)}");
            Diagnostics.MemoryMap.Log("после остановки");
        }
        catch (Exception ex) { Log.Warn("Engine", $"Сжатие кучи: {ex.Message}"); }
    });

    /// <summary>
    /// Кто занимает память. Буфер видео — это занятая часть арены, звук считается
    /// по числу блоков. Разница с памятью процесса — нативная часть: текстуры D3D,
    /// внутренние буферы Media Foundation, WPF и страницы, которые Windows ещё не
    /// забрала обратно.
    /// </summary>
    private void LogMemory()
    {
        long ring = _videoBuffer.TotalBytes;
        long audio = _audioBuffer.TotalBytes;
        long heap = GC.GetTotalMemory(false);
        long working = 0, priv = 0;
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            working = self.WorkingSet64;
            priv = self.PrivateMemorySize64;
        }
        catch { }

        // Сколько памяти держит закоммиченной сам сборщик мусора. Ключевая цифра:
        // разница между ней и частной памятью процесса — это нативная часть
        // (D3D, Media Foundation, WPF, драйвер). Без этого разделения спор
        // «кто занял гигабайт» не решается.
        long gcCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;

        static string Mb(long bytes) => $"{bytes / (1024 * 1024)} МБ";
        // Частная память — то, что процесс закоммитил и обязан освободить сам;
        // рабочий набор (его показывает диспетчер задач) система урезает по своему
        // усмотрению, поэтому судить по нему нельзя.
        // Коммит сборщика — состояние НА МОМЕНТ ПОСЛЕДНЕЙ СБОРКИ, а не на сейчас.
        // При SustainedLowLatency блокирующие сборки второго поколения подавлены,
        // поэтому число может быть старым, и тогда «нативная» вбирает в себя рост
        // управляемой кучи. Счётчик сборок показывает, обновилось ли оно вообще.
        int gen2 = GC.CollectionCount(2);

        Log.Info("Engine", $"Память: буфер видео {Mb(ring)}, звук {Mb(audio)}, " +
                           $"живых объектов {Mb(heap)}, коммит сборщика {Mb(gcCommitted)} (сборок gen2 {gen2}), " +
                           $"нативная ~{Mb(Math.Max(0, priv - gcCommitted))}, " +
                           $"частная всего {Mb(priv)}, рабочий набор {Mb(working)}");
        LogMemoryBreakdown();
    }

    /// <summary>
    /// Подробная раскладка памяти раз в минуту: что из занятого — полезные кадры
    /// повтора, что — запас и накладные расходы, сколько держат сборщик, DLL и
    /// видеокарта. Цель — отличить «так устроено» от «есть что ужать».
    /// </summary>
    private void LogMemoryBreakdown()
    {
        static string Mb(long bytes) => $"{bytes / (1024 * 1024)} МБ";
        try
        {
            var v = _videoBuffer.GetMemoryStats();
            int seconds = (int)(_videoBuffer.MaxDurationTicks / 10_000_000);
            Log.Info("Memory",
                $"Повтор: кадры {Mb(v.PayloadBytes)} (из них последние {seconds} с — {Mb(v.NeededBytes)}, " +
                $"запас сверх длины {Mb(v.PayloadBytes - v.NeededBytes)}), с довесками кольца {Mb(v.UsedBytes)}, " +
                $"у сохраняемого снимка {Mb(v.SnapshotBytes)}; " +
                $"{(v.OnDisk ? "на диске" : "в RAM")} выдано {Mb(v.ResidentBytes)} ({v.ResidentChunks} блоков по 16 МБ), " +
                $"накладные {Mb(Math.Max(0, v.ResidentBytes - v.UsedBytes))}, резерв адресов {Mb(v.ReservedAddressBytes)}; " +
                $"пакетов {v.Packets}, ключевых {v.Keyframes}, мест в кольце записей {v.RingSlots}. " +
                $"Звук: занято {Mb(_audioBuffer.TotalBytes)} из выделенных {Mb(_audioBuffer.CapacityBytes)}");

            Log.Info("Memory", $"Медиаданные: все RAM-арены {Mb(NativeArenaStorage.AllBytes)}, " +
                $"очередь записи {Mb(_recorder?.QueuedBytes ?? 0)}, снимки AAC {Mb(Interlocked.Read(ref _queuedAudioBytes))}, " +
                $"клипов в работе {Volatile.Read(ref _saveCount)}");
            var gc = GC.GetGCMemoryInfo();
            var gens = gc.GenerationInfo;
            long loh = gens.Length > 3 ? gens[3].SizeAfterBytes : 0;
            long poh = gens.Length > 4 ? gens[4].SizeAfterBytes : 0;
            var map = Diagnostics.MemoryMap.Breakdown();
            int threads = 0, handles = 0;
            long working = 0, priv = 0;
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                threads = self.Threads.Count;
                handles = self.HandleCount;
                working = self.WorkingSet64;
                priv = self.PrivateMemorySize64;
            }
            catch { }
            Log.Info("Memory",
                $"Процесс: рабочий набор {Mb(working)}, частная {Mb(priv)}; закоммичено: частные области {Mb(map.Private)} " +
                $"({map.PrivateRegions} шт), образы DLL {Mb(map.Image)}, отображения {Mb(map.Mapped)}; " +
                $"сборщик: живых {Mb(GC.GetTotalMemory(false))}, куча {Mb(gc.HeapSizeBytes)}, LOH {Mb(loh)}, POH {Mb(poh)}, " +
                $"фрагментация {Mb(gc.FragmentedBytes)}, коммит {Mb(gc.TotalCommittedBytes)}; " +
                $"потоков {threads}, дескрипторов {handles}; LibVLC {(Diagnostics.MemoryMap.IsModuleLoaded("libvlc.dll") ? "загружен" : "не загружен")}");

            Log.Info("Memory",
                $"Видеокарта: {Diagnostics.GpuResourceLedger.Summary()}; кодирование — {_pipeline.Encoder?.ResourceSummary() ?? "нет"}");
        }
        catch (Exception ex) { Log.Warn("Memory", $"Раскладка памяти недоступна: {ex.Message}"); }
    }

    // Вотчдог захвата: если WGC замолчал надолго (монитор выключился по AFK, сон,
    // сброс драйвера) — сессия захвата может умереть насовсем. Буфер при этом жив
    // (пейсер дублирует последний кадр), но реальная картинка не вернётся сама.
    // Каждые 5 сек проверяем приток кадров; тишина >15 сек запускает общую
    // generation-safe пересборку и при необходимости смену backend.
    private System.Threading.Timer? _watchdog;
    private CaptureProcessingWatchdog _processingWatchdog = new();

    /// <summary>
    /// Сторож прогресса потока DDA. Кадров на статичном экране нет законно,
    /// поэтому смотрим на возвраты цикла захвата из API (включая WAIT_TIMEOUT),
    /// а не на счётчик кадров. Порог 8 с подтверждается двумя наблюдениями
    /// подряд: после общего зависания ПК одного устаревшего наблюдения мало, а
    /// штатное пересоздание дупликации (до 5 с ожидания доступности) не должно
    /// приниматься за мёртвый поток.
    /// </summary>
    private readonly DdaProgressWatchdog _ddaProgress = new(
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(2.5),
        requiredConfirmations: 2,
        qpcFrequency: System.Diagnostics.Stopwatch.Frequency);
    private bool _ddaSuspectLogged;

    private long _wdLastReceived = -1;
    private DateTime _wdLastActivity = DateTime.UtcNow;
    private bool _wdEpisodeLogged; // логируем только начало эпизода тишины, не каждые 15 сек
    private bool _wdSilenceLogged; // ранняя запись с обстановкой — один раз на эпизод
    private double _wdLastRate;    // кадров в секунду в последнем живом окне

    // ---------------- Посекундная диагностика провалов ----------------
    //
    // Поминутной сводки мало: она усредняет провал вместе с нормальной работой и
    // не даёт отличить три разных болезни друг от друга —
    //   A) кончается видеопамять: бюджет падает, кадры перестают приходить И кодироваться;
    //   B) молчит захват: бюджет в норме, кадры не приходят, очередь пуста;
    //   C) не тянет энкодер: кадры приходят, очередь полна, запросов MFT мало.
    // Поэтому пока идёт провал, пишем строку раз в секунду, а в норме молчим.

    private System.Threading.Timer? _probeTimer;
    private long _probeRecv, _probeEnc, _probeReq, _probeDrop, _probeDup;
    private long _probeLastTimestamp;
    private int _probeRunning;
    private bool _probeEpisode;
    private int _probeQuiet;

    /// <summary>Ниже этого числа ЗАКОДИРОВАННЫХ кадров в секунду считаем, что идёт провал.</summary>
    private const int ProbeFpsFloor = 45;

    /// <summary>
    /// Короче этого окна замер выбрасываем целиком.
    ///
    /// ЗАЧЕМ. Таймер зовут раз в секунду, но после долгой паузы процесса (просадка в
    /// подкачку, блокирующая сборка мусора) система отдаёт накопившиеся срабатывания
    /// подряд. Второе приходит через миллисекунду после первого, и деление на это
    /// окно превращает единичные приращения счётчиков в бессмыслицу. Живой пример:
    ///
    ///     23:10:36.264 [Probe] получено 4, закодировано 9, запросов 8, дублей 6
    ///     23:10:36.264 [Probe] получено 0, закодировано 0, запросов 1311, дублей 2623
    ///
    /// Во второй строке — три реальных кадра, поделённые на миллисекунду. Такая строка
    /// не просто бесполезна: она попадает ровно в тот момент, когда читают лог из-за
    /// настоящего сбоя, и уводит расследование в сторону.
    /// </summary>
    private const double ProbeMinWindowSeconds = 0.25;

    // Игра может дёргаться даже при ровных 60 кадрах/с в файле. Снимаем
    // короткие окна независимо от провалов записи, включая хвост перед выключением.
    private Hardware.GpuEngineLoad? _adapterLoad;
    private long _performanceStart, _performanceEncoded;

    private void LogPerformance(long now)
    {
        var pipeline = _pipeline;
        if (_performanceStart == 0 || pipeline.Capture is not { } cap || pipeline.Encoder is not { } enc) return;
        double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(_performanceStart, now).TotalSeconds;
        if (seconds <= 0) return;
        long encoded = Interlocked.Read(ref enc.FramesEncoded);
        double fps = (encoded - _performanceEncoded) / seconds;
        _performanceStart = now;
        _performanceEncoded = encoded;
        var publish = pipeline.CapturePublishTime.Take();
        var pool = pipeline.GpuTimer?.TakePoolCopyTime() ?? default;
        var queue = enc.TakeQueuePerformance();
        string memory = GpuInfo.Usage(cap.D3DDevice) is { } v ? $"{v.UsedMb}/{v.BudgetMb} МБ" : "н/д";
        string gpu = _adapterLoad?.SampleAdapter() ?? "GPU нет данных";
        static string Timing(LatencyStats.Summary s) => s.Count == 0 ? "н/д" : $"{s.P95:F2}/{s.Max:F2}";
        Log.Info("Performance", $"{_captureBackend} #{pipeline.Id}, {seconds:F1} с, " +
            $"копий/с {publish.Count / seconds:F1}, запись {fps:F1} к/с | {gpu}, Aura/бюджет {memory} | " +
            $"p95/макс мс: публикация CPU {Timing(publish)}, копия после NV12/P010 GPU {Timing(pool)} ({pool.Count}), " +
            $"ожидание в очереди {Timing(queue.Wait)} | очередь {queue.Depth}/{enc.MaxQueue}, старейший {queue.OldestMs:F1} мс");
    }

    private void TryLogPerformance(long now)
    {
        try { LogPerformance(now); }
        catch (Exception ex) { Log.Warn("Performance", ex.Message); }
    }

    private void FinishPerformanceProbe()
    {
        TryLogPerformance(System.Diagnostics.Stopwatch.GetTimestamp());
        _performanceStart = 0;
        _adapterLoad?.Dispose();
        _adapterLoad = null;
    }

    private void StartCaptureProbe()
    {
        if (_pipeline.Capture is { } capture && GpuInfo.Of(capture.D3DDevice) is { } adapter)
            _adapterLoad = new Hardware.GpuEngineLoad(adapter.Luid);
        // Пока запускались звук и счётчики PDH, видеопоток уже мог выдать кадры.
        _pipeline.CapturePublishTime.Take();
        _pipeline.GpuTimer?.TakePoolCopyTime();
        _pipeline.Encoder?.TakeQueuePerformance();
        _performanceEncoded = _pipeline.Encoder is { } encoder ? Interlocked.Read(ref encoder.FramesEncoded) : 0;
        _performanceStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _probeEpisode = false;
        _probeQuiet = 0;
        _probeRecv = _probeEnc = _probeReq = _probeDrop = _probeDup = 0;
        _probeLastTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        Volatile.Write(ref _probeRunning, 0);
        _probeTimer?.Dispose();
        _probeTimer = new System.Threading.Timer(_ => Probe(), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void Probe()
    {
        // System.Threading.Timer допускает reentrancy: под нагрузкой следующий tick
        // может прийти до завершения предыдущего и дважды сдвинуть общие счётчики.
        if (Interlocked.CompareExchange(ref _probeRunning, 1, 0) != 0) return;
        try { ProbeCore(); }
        finally { Volatile.Write(ref _probeRunning, 0); }
    }

    private void ProbeCore()
    {
        var cap = _pipeline.Capture;
        var enc = _pipeline.Encoder;
        long generation = Interlocked.Read(ref _captureGeneration);
        CaptureBackend backend = _captureBackend;
        if (cap is null || enc is null || !_pipelineOpen || _stopRequested) return;

        try
        {
            // Длину окна меряем ПЕРВЫМ делом и на слишком коротком окне выходим,
            // НЕ тронув ни одного счётчика: иначе приращения этого миллисекундного
            // огрызка пропали бы из следующего, честного замера (см. ProbeMinWindowSeconds).
            long sampleTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            double sampleSeconds = (sampleTimestamp - _probeLastTimestamp) /
                                   (double)System.Diagnostics.Stopwatch.Frequency;
            if (sampleSeconds < ProbeMinWindowSeconds) return;
            _probeLastTimestamp = sampleTimestamp;

            long recv = cap.FramesReceived, encoded = enc.FramesEncoded;
            long req = enc.InputRequests, drop = enc.FramesDroppedRealQueue, dup = enc.FramesDuplicated;

            long dRecv = recv - _probeRecv, dEnc = encoded - _probeEnc, dReq = req - _probeReq;
            long dDrop = drop - _probeDrop, dDup = dup - _probeDup;
            _probeRecv = recv; _probeEnc = encoded; _probeReq = req; _probeDrop = drop; _probeDup = dup;

            static long PerSecond(long delta, double seconds) =>
                (long)Math.Round(Math.Max(0, delta) / seconds);
            long fpsRecv = PerSecond(dRecv, sampleSeconds);
            long fpsEnc = PerSecond(dEnc, sampleSeconds);
            long fpsReq = PerSecond(dReq, sampleSeconds);
            long fpsDrop = PerSecond(dDrop, sampleSeconds);
            long fpsDup = PerSecond(dDup, sampleSeconds);

            if (System.Diagnostics.Stopwatch.GetElapsedTime(_performanceStart, sampleTimestamp).TotalSeconds >= 4.9)
                TryLogPerformance(sampleTimestamp);

            bool gameForeground = _gameCaptureRecovery.Target is not null &&
                                  SystemIntegration.DesktopSession.IsDefaultInputDesktop();
            var health = _captureHealth.Observe(new CaptureHealthSample(
                    backend,
                    _settings.Current.Fps,
                    (int)Math.Clamp(fpsRecv, 0, int.MaxValue),
                    (int)Math.Clamp(fpsEnc, 0, int.MaxValue),
                    (int)Math.Clamp(fpsDup, 0, int.MaxValue),
                    gameForeground,
                    DateTimeOffset.UtcNow - _pipelineStartedAt),
                DateTimeOffset.UtcNow);

            if (health.SwitchBackend)
            {
                string metrics = $"{health.Reason}; получено {fpsRecv}, закодировано {fpsEnc}, дублей {fpsDup} кадр/с";
                OnCaptureFailed(new CaptureFailure(
                    CaptureFailureKind.BackendStalled,
                    new InvalidOperationException("WGC capture starvation"), metrics,
                    generation, ActiveCaptureTarget()?.Revision ?? 0), generation);
                return;
            }

            // Смотрим ТОЛЬКО на кодирование: именно оно попадает в файл. Низкий
            // приток от WGC сам по себе нормален — на малоподвижной картинке система
            // отдаёт меньше кадров, а пейсер добивает сетку дубликатами, и запись
            // остаётся ровной. По прежнему порогу «или захват, или кодирование»
            // диагностика срабатывала 725 раз за день на совершенно здоровой работе
            // и топила в себе настоящие провалы.
            bool bad = fpsEnc < ProbeFpsFloor;

            // Хвост после восстановления: по нему видно, что именно поднялось первым
            if (!bad && _probeEpisode && ++_probeQuiet > 3) { _probeEpisode = false; _probeQuiet = 0; return; }
            if (!bad && !_probeEpisode) return;
            if (bad) _probeQuiet = 0;

            if (!_probeEpisode)
            {
                _probeEpisode = true;
                Log.Warn("Probe", "Провал записи — посекундная диагностика (кадры/с: получено, закодировано, " +
                                  "запросов MFT, дублей, дропов | backend/broker/cursor | очередь | видеопамять)");
                // Чем кодировали в момент провала: без этого по логу не понять,
                // виноваты настройки энкодера или нагрузка игры
                if (_pipeline.Encoder is { } e)
                    Log.Warn("Probe", $"Энкодер при провале: {e.Width}x{e.Height}@{e.Fps}, " +
                                      $"{(e.NvencDescription is { Length: > 0 } d ? d : "MFT")}" +
                                      $"{(e.NvencLoadLevel is { Length: > 0 } l ? $", ступень нагрузки «{l}»" : "")}, " +
                                      $"буфер {_videoBuffer.TotalBytes >> 20} МБ");
            }

            string vram = GpuInfo.Usage(cap.D3DDevice) is { } v
                ? $"{v.UsedMb}/{v.BudgetMb} МБ"
                : "нет данных";
            var broker = _pipeline.FrameBroker?.GetDiagnostics(cap.InvalidCursorShapes)
                ?? new Diagnostics.CaptureBrokerDiagnostics(
                    generation, 0, 0, 0, 0, 0, cap.InvalidCursorShapes);
            long now100Nanoseconds = (long)(sampleTimestamp *
                (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
            long frameAgeMilliseconds = Diagnostics.CaptureBrokerDiagnostics.AgeMilliseconds(
                now100Nanoseconds, broker.LatestTimestamp);

            string captureLabel = backend switch
            {
                CaptureBackend.Wgc => "WGC-monitor",
                CaptureBackend.DesktopDuplication => "DDA",
                CaptureBackend.MinecraftOpenGl => "OpenGL-game",
                _ => backend.ToString()
            };
            string routeDetails = "";
            if (cap is MinecraftGameCaptureSource minecraft)
            {
                Diagnostics.CaptureRouteProbeDiagnostics route = minecraft.GetRouteDiagnostics();
                captureLabel = route.Label;
                routeDetails = $"/epoch {route.RouteEpoch}/hook {route.HookState}:{route.HookError}/" +
                               $"heartbeat {route.HookHeartbeatAgeMilliseconds} мс/" +
                               $"issued {route.FramesIssued}/mapped {route.FramesMapped}/" +
                               $"published {route.FramesPublished}/rejected {route.FramesRejected}/" +
                               $"uploaded {route.FramesUploaded}";
            }
            GameCaptureTarget? target = ActiveCaptureTarget() ?? _gameCaptureRecovery.Target;
            string targetLabel = target is GameCaptureTarget current
                ? $"{current.ExecutableName}/hwnd 0x{current.Hwnd.ToInt64():X}/" +
                  $"pid {current.ProcessId}/r{current.Revision}"
                : "нет";
            CaptureEpisode episode = _gameCaptureRecovery.Episode;

            // Строку pull-режима печатаем только когда он включён: в обычном режиме
            // эти счётчики нулевые и в логе только мешают.
            string pullDetails = Encoding.PullPacing.Enabled
                ? $" | pull свежих {Interlocked.Read(ref enc.PullSelected)}/" +
                  $"повторов {Interlocked.Read(ref enc.PullRepeated)}/" +
                  $"просрочено {Interlocked.Read(ref enc.PullOverdue)}/" +
                  $"возраст {Interlocked.Read(ref enc.PullMaxSlotAgeTicks) / 10_000.0:F1} мс"
                : "";
            Log.Info("Probe", $"получено {fpsRecv}, закодировано {fpsEnc}, запросов {fpsReq}, " +
                              $"дублей {fpsDup}, дропов {fpsDrop} | {captureLabel}/gen {broker.Generation}{routeDetails} " +
                              $"target {targetLabel}/quarantine {episode.Quarantines} | " +
                              $"broker {broker.FramesPublished}/drop {broker.FramesDroppedNoSlot}/" +
                              $"reject {broker.FramesRejected}/" +
                              $"age {frameAgeMilliseconds} мс | cursor rev {broker.CursorRevision}/" +
                              $"invalid {broker.InvalidCursorShapes} | DDA storms {_ddaStormCount} | " +
                              $"очередь {enc.QueueDepth}/{enc.MaxQueue} " +
                              $"(пул {enc.PoolSlots}) | VRAM {vram}{pullDetails}");
        }
        catch (Exception ex) { Log.Warn("Probe", $"Диагностика прервана: {ex.Message}"); }
    }

    private int _wedgeCount;
    private long _wdEncoded;
    private DateTime _wdEncodedAt;
    private long _wdLastTickMs;
    private int _wdFrozenStreak;

    /// <summary>
    /// Сторож проснулся с опозданием: значит, стоял не энкодер, а весь процесс
    /// (система не давала работать: нехватка памяти, подкачка, зависание
    /// драйвера целиком). У друга в Project Zomboid так замирало всё сразу на 5–20 с:
    /// микшер звука отставал на столько же, а вызовы NVENC шли ещё за 12 мс до
    /// проверки. Сторож считал это зависанием видеокарты, пересобирал конвейер, а
    /// на втором разе выключал повтор. Теперь после такой паузы отсчёт тишины
    /// энкодера начинается заново.
    /// </summary>
    private bool ProcessWasFrozen(out double frozenSeconds)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Exchange(ref _wdLastTickMs, now);
        frozenSeconds = last == 0 ? 0 : (now - last) / 1000.0;
        if (frozenSeconds <= 2.5) { _wdFrozenStreak = 0; return false; }
        // Сторож опаздывает раз за разом: пул потоков задушен самим зависанием
        // видеокарты. Тогда проверку энкодера не откладываем бесконечно.
        return ++_wdFrozenStreak <= 3;
    }

    /// <summary>Свободная физическая память системы и подкачка, для строки в логе.</summary>
    private static string SystemMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status)) return "память системы неизвестна";
        return $"свободно {status.AvailPhys >> 20} из {status.TotalPhys >> 20} МБ памяти, " +
               $"занято {status.MemoryLoad}%, свободно подкачки {status.AvailPageFile >> 20} МБ";
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    /// <summary>Медленные секунды выхода энкодера за последнюю минуту (см. EncoderStallPolicy).</summary>
    private readonly Queue<DateTime> _wdSlowWindows = new();

    // Замеры видеокарты, пока энкодер молчит: наши движки и 3D всех процессов (игра)
    private Aura.Core.Hardware.GpuProcessActivity? _wdOurGpu;
    private Aura.Core.Hardware.GpuCounterQuery? _wdAllGraphics;
    private double _wdSilentOurGpu = -1, _wdSilentGraphics = -1;

    /// <summary>
    /// Встал ли конвейер целиком. Главный признак жизни — закодированные кадры:
    /// после первого кадра пейсер добивает частоту дубликатами, и энкодер выдаёт
    /// ровно fps кадров в секунду ВСЕГДА — на любом захвате, на статичном экране,
    /// под любой игрой. Ноль за несколько секунд бывает только при взаимной
    /// блокировке на устройстве видеокарты (NVENC, захват и копии кадров делят
    /// один замок). Раньше такой конвейер стоял до перезапуска программы: на DDA
    /// сторожа не было вовсе, а на WGC он смотрел только на кадры захвата.
    /// </summary>
    private bool EncoderWedged(out double stuck, out bool starving)
    {
        stuck = 0;
        starving = false;
        var encoder = _pipeline.Encoder;
        if (encoder is null || !_encodedStreamReady) { _wdEncoded = -1; return false; }

        long encoded = Interlocked.Read(ref encoder.FramesEncoded);
        var now = DateTime.UtcNow;
        // Пока не было ни одного кадра, дубликатам не с чего браться: DDA на
        // статичном экране законно молчит с самого старта.
        if (encoded == 0 || encoded != _wdEncoded)
        {
            if (_wdEncoded > 0 && EncoderStallPolicy.IsSlow(
                    encoded - _wdEncoded, (now - _wdEncodedAt).TotalSeconds, encoder.Fps))
                _wdSlowWindows.Enqueue(now);
            _wdEncoded = encoded;
            _wdEncodedAt = now;
            if (_wdSilentOurGpu >= 0 || _wdSilentGraphics >= 0)
            {
                _wdOurGpu?.Reset();
                _wdAllGraphics?.Reset();
                _wdSilentOurGpu = _wdSilentGraphics = -1;
            }
            return false;
        }
        stuck = (now - _wdEncodedAt).TotalSeconds;
        if (stuck >= 1.5) SampleGpuDuringSilence();
        while (_wdSlowWindows.Count > 0 &&
               (now - _wdSlowWindows.Peek()).TotalSeconds > EncoderStallPolicy.StarvationMemorySeconds)
            _wdSlowWindows.Dequeue();
        starving = EncoderStallPolicy.IsStarved(_wdSlowWindows.Count, _wdSilentGraphics);
        if (stuck < EncoderStallPolicy.ThresholdSeconds(Volatile.Read(ref _wedgeCount), starving)) return false;
        _wdEncodedAt = now;   // один эпизод — одна пересборка
        return true;
    }

    /// <summary>
    /// Пока энкодер молчит, раз в секунду: заняты ли наши движки видеокарты и
    /// насколько её грузят все процессы. Первый замер только запускает счёт.
    /// </summary>
    private void SampleGpuDuringSilence()
    {
        _wdOurGpu ??= new Aura.Core.Hardware.GpuProcessActivity();
        _wdAllGraphics ??= Aura.Core.Hardware.GpuCounterQuery.TryCreate(@"\GPU Engine(*engtype_3D)\Utilization Percentage");
        if (_wdOurGpu.Sample() is double ours) _wdSilentOurGpu = Math.Max(_wdSilentOurGpu, ours);
        if (_wdAllGraphics?.SampleBusiest() is double all) _wdSilentGraphics = Math.Max(_wdSilentGraphics, all);
    }

    private string SilenceGpuReport() =>
        $"наши движки GPU до {(_wdSilentOurGpu < 0 ? "?" : _wdSilentOurGpu.ToString("F0"))}%, " +
        $"3D всех процессов до {(_wdSilentGraphics < 0 ? "?" : _wdSilentGraphics.ToString("F0"))}%";

    private bool _wdStaticLogged;
    private DateTime? _wdEvidenceSince;
    private (int X, int Y) _wdCursor;
    private uint _wdInputTick;

    /// <summary>Сколько секунд сверх обычного порога ждать, если поломку выдаёт только клавиатура.</summary>
    private const double KeyboardEvidenceGrace = 7;

    private static bool OnScreen((int X, int Y, int Width, int Height, double Scale)? screen, (int X, int Y) point) =>
        screen is not { } r ||
        point.X >= r.X && point.X < r.X + r.Width && point.Y >= r.Y && point.Y < r.Y + r.Height;

    /// <summary>Окно на переднем плане стоит на записываемом мониторе (по центру окна).</summary>
    private static bool ForegroundOnScreen((int X, int Y, int Width, int Height, double Scale)? screen)
    {
        if (screen is null) return true;
        IntPtr hwnd = Aura.Core.Interop.NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !Aura.Core.Interop.NativeMethods.GetWindowRectRaw(hwnd, out var rect)) return true;
        return OnScreen(screen, ((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2));
    }

    private static (int X, int Y) CursorPosition() =>
        GetCursorPos(out var p) ? (p.X, p.Y) : (int.MinValue, int.MinValue);

    private static uint LastInputTick()
    {
        var info = new LastInputInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Time : 0;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size, Time; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private void StartCaptureWatchdog()
    {
        _watchdog?.Dispose();
        _watchdog = null;

        // DDA не присылает кадры, пока изображение рабочего стола не меняется —
        // это штатное поведение AcquireNextFrame, а не зависание. Тишину захвата
        // для него не проверяем, но живость энкодера — да (см. EncoderWedged).
        // То же верно и для DDA в изолированном воркере: тишина кадров на статичном
        // столе там такая же норма, а живость воркера проверяет его собственный сторож.
        bool checkCaptureSilence = _pipeline.Capture is not (DesktopDuplicationSource or RemoteDesktopDuplicationSource);

        _wdLastReceived = -1;
        _wdLastRate = 0;
        _processingWatchdog = new();
        _ddaProgress.Reset();
        _ddaSuspectLogged = false;
        _wdLastActivity = DateTime.UtcNow;
        _wdEvidenceSince = null;
        _wdStaticLogged = false;
        _wdCursor = CursorPosition();
        _wdInputTick = LastInputTick();
        _wdEncoded = -1;
        _wdEncodedAt = DateTime.UtcNow;
        _wdLastTickMs = 0;
        _wdFrozenStreak = 0;
        _wdSlowWindows.Clear();
        _wdSilentOurGpu = _wdSilentGraphics = -1;
        _watchdog = new System.Threading.Timer(_ =>
        {
            try
            {
                var pipeline = _pipeline;
                var cap = pipeline.Capture;
                bool frozen = ProcessWasFrozen(out double frozenSeconds);
                if (cap is null || !_pipelineOpen || _stopRequested) return;

                if (frozen)
                {
                    Log.Warn("Engine", $"Процесс Aura стоял {frozenSeconds:F1} с целиком (система не давала работать; " +
                                       $"{SystemMemory()}) — это не зависание энкодера, проверку начинаю заново");
                    _wdEncoded = -1;
                    _wdEncodedAt = DateTime.UtcNow;
                    _wdLastActivity = DateTime.UtcNow;
                    return;
                }

                // Зависание самого потока Desktop Duplication. Раньше сторож DDA не
                // смотрел вовсе (тишина кадров на статичном экране — норма), и поток,
                // вставший внутри драйвера, обнаруживался только когда человек жал
                // «стоп»: к этому моменту энкодер бесконечно дублировал последний
                // кадр, а восстановление потом 131 раз пыталось открыть занятый выход.
                if (cap is ICaptureDiagnostics captureDiagnostics &&
                    captureDiagnostics.TryGetDiagnostics(out CaptureDiagnosticsSnapshot dda))
                {
                    long nowQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                    long qpcFrequency = System.Diagnostics.Stopwatch.Frequency;
                    var sample = new DdaProgressSample(
                        dda.LoopSequence, dda.LastLoopProgressQpc, dda.PublishedQpc,
                        dda.Phase, dda.Generation);
                    DdaProgressVerdict verdict = _ddaProgress.Observe(sample, nowQpc);
                    if (verdict == DdaProgressVerdict.Frozen)
                    {
                        _ddaSuspectLogged = false;
                        Log.Warn("Engine", $"Сторож проснулся с опозданием — прогресс DDA проверяю заново " +
                                           $"(одно устаревшее наблюдение не повод останавливать захват): " +
                                           dda.Describe(nowQpc, qpcFrequency));
                    }
                    else if (verdict == DdaProgressVerdict.Suspect)
                    {
                        if (!_ddaSuspectLogged)
                        {
                            _ddaSuspectLogged = true;
                            Log.Warn("Engine", $"Поток DDA не возвращается из вызова " +
                                               $"{dda.SinceLoopProgressSeconds(nowQpc, qpcFrequency):F1} с — " +
                                               $"проверю ещё раз перед остановкой; {dda.Describe(nowQpc, qpcFrequency)}");
                        }
                    }
                    else if (verdict == DdaProgressVerdict.Progressing)
                    {
                        _ddaSuspectLogged = false;
                    }
                    else if (verdict == DdaProgressVerdict.Confirmed)
                    {
                        long hungGeneration = pipeline.Id;
                        if (TryBeginCaptureBlock(hungGeneration))
                        {
                            string context = dda.Describe(nowQpc, qpcFrequency);
                            _captureBlockedReason = $"поток Desktop Duplication не продвигается (фаза {dda.Phase})";
                            Log.Error("Engine", $"Поток DDA завис: {context}; {CaptureDiagnosticContext()}");
                            Diagnostics.StallDump.Request("DDA: поток захвата не продвигается",
                                context + "\n" + CaptureDiagnosticContext());
                            // Пометка ставится ДО остановки: даже если сам Stop не
                            // уложится в таймаут, новые нативные DuplicateOutput
                            // для этого выхода запускаться уже не будут.
                            HeldCaptureOutputs.TryHold(dda.MonitorDeviceId, dda.Generation,
                                "поток захвата не продвигается", context);
                            _ = Task.Run(() => BlockCaptureAfterDdaHang(hungGeneration));
                        }
                        return;
                    }
                }

                // FramesAccepted растёт ДО Convert: ошибки VP видны только по готовым кадрам.
                long processed = Interlocked.Read(ref pipeline.FramesProcessed);
                if (_processingWatchdog.Observe(cap.FramesReceived, processed,
                        TimeSpan.FromMilliseconds(Environment.TickCount64),
                        pipeline.Encoder?.InputQueueSaturated == true))
                {
                    _processingWatchdog = new();
                    Log.Error("Engine", $"Живые кадры не обрабатываются 5 с " +
                                        $"(получено {cap.FramesReceived}, обработано {processed}) — пересобираю конвейер");
                    OnCaptureFailed(new CaptureFailure(
                        CaptureFailureKind.DeviceLost,
                        new InvalidOperationException("кадры захвата не обрабатываются"),
                        "все кадры захвата отбрасываются",
                        pipeline.Id,
                        ActiveCaptureTarget()?.Revision ?? 0), pipeline.Id);
                    return;
                }

                if (EncoderWedged(out double stuck, out bool starving))
                {
                    // Устройство удалено: это настоящая потеря видеокарты (Windows
                    // сбросила её через TDR), а не тишина. Пересборка на новом устройстве.
                    if (_pipeline.Encoder?.DeviceRemoved() is string removed)
                    {
                        Log.Error("Engine", $"Энкодер молчит {stuck:F1} с, устройство удалено ({removed}) — пересобираю конвейер");
                        long lostGeneration = Interlocked.Read(ref _captureGeneration);
                        OnCaptureFailed(new CaptureFailure(
                            CaptureFailureKind.DeviceLost,
                            new InvalidOperationException($"устройство удалено: {removed}"),
                            "видеокарта сброшена",
                            lostGeneration,
                            ActiveCaptureTarget()?.Revision ?? 0), lostGeneration);
                        return;
                    }
                    // Встал прямой NVENC: пишем, на каком вызове, и до перезапуска
                    // программы кодируем через MFT — новая сессия NVENC рядом с
                    // зависшей не оживёт. Но не при голодании: там NVENC жив, а
                    // переход на MFT только очистил бы буфер повтора.
                    bool remoteHost = _pipeline.Encoder is { RemoteNvenc: true };
                    if (_pipeline.Encoder is { DirectNvenc: true } wedgedEncoder)
                    {
                        string nvencTrace = wedgedEncoder.NvencTrace() ?? "";
                        Diagnostics.StallDump.Request("NVENC не выдаёт кадры",
                            $"энкодер молчит {stuck:F1} с, голодание: {starving}, гост: {remoteHost}\n{nvencTrace}");
                        Log.Error("Engine", $"NVENC STALL: энкодер молчит {stuck:F1} с{(starving ? " при занятой видеокарте" : "")}; {SilenceGpuReport()}. Память: {SystemMemory()}. Состояние NVENC:\n{nvencTrace}");
                        if (remoteHost)
                        {
                            // NVENC в отдельном процессе: хост просто убивается, видеопамять
                            // освобождает система, новый конвейер поднимет новый хост с тем
                            // же NVENC — повтор не очищается. Голодание отказом не считается.
                            wedgedEncoder.AbortHost($"энкодер молчит {stuck:F1} с — хост убит сторожем", countFailure: !starving);
                        }
                        // Поток пять секунд и дольше сидит внутри вызова драйвера — это не
                        // голодание: 8 ноября 2026 новая сессия NVENC рядом с такой встала на
                        // 12-м кадре на 21 с. Строку пишет aura_nvenc_trace (nvenc_shim.c).
                        else if (!starving ||
                                 (System.Text.RegularExpressions.Regex.Match(nvencTrace, @"ВНУТРИ ВЫЗОВА уже (\d+) мс") is { Success: true } inCall &&
                                  long.Parse(inCall.Groups[1].Value) >= 5000))
                        {
                            VideoEncoder.DirectNvencDisabled = true;
                            Interlocked.Increment(ref NvencStats.FatalErrors);
                        }
                    }
                    // Второй эпизод за сессию — видеокарта в этом процессе уже не
                    // оправится: каждая следующая пересборка вставала бы снова и
                    // оставляла брошенный конвейер (память и крутящийся в драйвере
                    // поток). Раньше так набегало 12 пересборок, 6 ГБ и 100% процессора.
                    // Сюда попадаем только после 20 с полной тишины (EncoderStallPolicy):
                    // энкодер, которого душит игра, столько не молчит.
                    // С хостом NVENC брошенных конвейеров нет: убитый хост ничего не
                    // оставляет в Aura. Повторы ограничивает счёт отказов хоста (после
                    // третьего MFT), а здесь останавливаемся только без хоста.
                    if (Interlocked.Increment(ref _wedgeCount) > 1 && !remoteHost)
                    {
                        Log.Error("Engine", $"Энкодер снова встал ({stuck:F1} с без кадров; {SilenceGpuReport()}) — видеокарта не отвечает, " +
                                            "повтор выключаю, чтобы не копить брошенные конвейеры");
                        _ = Task.Run(() =>
                        {
                            try { Stop(); } catch (Exception ex) { Log.Error("Engine", ex); }
                            Warning?.Invoke("Запись остановлена: видеокарта перестала отвечать. Перезапустите Aura.");
                        });
                        return;
                    }
                    Log.Error("Engine", $"Энкодер не выдал ни одного кадра {stuck:F1} с при живом устройстве " +
                                        $"({SilenceGpuReport()}) — " +
                                        (starving ? "видеокарту занимает игра, пересобираю конвейер на том же энкодере"
                                                  : "взаимная блокировка, пересобираю конвейер"));
                    long wedgedGeneration = Interlocked.Read(ref _captureGeneration);
                    // Встал энкодер, а не захват: пересобираем на том же захвате
                    OnCaptureFailed(new CaptureFailure(
                        CaptureFailureKind.DeviceLost,
                        new InvalidOperationException($"энкодер молчит {stuck:F0} с"),
                        "конвейер встал",
                        wedgedGeneration,
                        ActiveCaptureTarget()?.Revision ?? 0), wedgedGeneration);
                    return;
                }
                if (!checkCaptureSilence) return;

                long received = cap.FramesReceived;
                if (received != _wdLastReceived)
                {
                    // Запоминаем темп последнего живого окна: по нему и судим, тишина
                    // это поломка или законное затишье (см. ниже).
                    var now = DateTime.UtcNow;
                    double window = (now - _wdLastActivity).TotalSeconds;
                    if (_wdLastReceived >= 0 && window > 0.5)
                        _wdLastRate = (received - _wdLastReceived) / window;

                    _wdLastReceived = received;
                    _wdLastActivity = now;
                    _wdEpisodeLogged = false;
                    _wdSilenceLogged = false;
                    _wdStaticLogged = false;
                    _wdEvidenceSince = null;
                    _wdCursor = CursorPosition();
                    _wdInputTick = LastInputTick();
                    return;
                }
                double silent = (DateTime.UtcNow - _wdLastActivity).TotalSeconds;

                // Порог пересборки зависит от того, ЧТО мы снимаем.
                //
                // Игра показывает кадры непрерывно, поэтому её молчание дольше пяти
                // секунд — это уже сломанный захват, и ждать пятнадцать значит подарить
                // буферу десять секунд пустоты. На рабочем столе всё наоборот: WGC
                // отдаёт кадры по композиции, а если на экране ничего не меняется,
                // композиции может не быть вовсе. Там короткий порог давал бы ложные
                // пересборки на ровном месте.
                var target = ActiveCaptureTarget();

                // Судим по ТЕМПУ последнего живого окна, а не по тому, что снимаем.
                //
                // WGC отдаёт кадры по композиции рабочего стола. Если на экране ничего
                // не меняется, композиции может не быть вовсе, и молчание там законно —
                // короткий порог давал бы пересборки на ровном месте. Но если секунду
                // назад шло шестьдесят кадров в секунду, а теперь ноль, это поломка,
                // и ждать пятнадцать секунд значит подарить буферу столько же пустоты.
                //
                // Отдельный случай — физически выключенный монитор. Событие питания при
                // этом не приходит вовсе: для Windows это отключение дисплея от шины,
                // а не погашенный экран. В логе такой эпизод выглядел как ровные 60 fps
                // и сразу за ними тишина.
                // Окно игры рисует кадры непрерывно: его молчание — уже поломка.
                const double rebuildAfter = 3;
                if (target is null)
                {
                    // РАБОЧИЙ СТОЛ. WGC присылает кадры только когда экран меняется, и
                    // молчание статичного экрана — норма, а не поломка. Раньше тишина
                    // после живого потока через 3 секунды пересобирала конвейер и
                    // переводила захват на Desktop Duplication: на каждой паузе у экрана.
                    // Теперь поломкой считается только молчание, когда экран ТОЧНО
                    // должен был измениться: WGC рисует курсор в кадр, и сдвиг мыши
                    // обязан дать кадр. Если курсор не записывается, признак — ввод с
                    // клавиатуры. Выключенный монитор без ввода тоже молчит законно;
                    // вернётся человек, сдвинет мышь — и если WGC не ожил, пересоберём.
                    bool cursorComposed = _settings.Current.RecordCursor;
                    var cursorNow = CursorPosition();
                    // Несколько мониторов: курсор, гуляющий по другому экрану, и ввод в
                    // окно на другом экране записываемый монитор не меняют. Раньше это
                    // считалось доказательством поломки, и захват пересобирался зря.
                    var screen = Aura.Core.Capture.MonitorLayout.For(_pipelineMonitorIndex);
                    bool cursorMoved = cursorNow != _wdCursor &&
                                       (OnScreen(screen, cursorNow) || OnScreen(screen, _wdCursor));
                    bool inputHappened = LastInputTick() != _wdInputTick && ForegroundOnScreen(screen);
                    // Экран блокировки, UAC и Ctrl+Alt+Del живут на отдельном защищённом
                    // рабочем столе, и WGC его не отдаёт. Ввод PIN там выглядел как
                    // «клавиши жмут, а кадров нет» и пересобирал захват на ровном месте.
                    bool secureDesktop = !SystemIntegration.DesktopSession.IsDefaultInputDesktop();
                    bool evidence = !secureDesktop &&
                                    (cursorComposed ? cursorMoved : inputHappened && !cursorMoved);
                    if (!evidence)
                    {
                        _wdEvidenceSince = null;
                        if (silent >= 3 && !_wdStaticLogged)
                        {
                            _wdStaticLogged = true;
                            Log.Info("Engine", "WGC молчит: экран не меняется — это норма, пейсер держит частоту дубликатами");
                        }
                        return;
                    }
                    // Между записью и чтением поле может обнулить второй колбэк сторожа
                    // (старый таймер ещё в полёте после пересоздания), и .Value бросал
                    // «Nullable object must have a value» — процесс падал вместе с
                    // несохранённым клипом. Берём копию: она стать null уже не может.
                    DateTime evidenceSince = _wdEvidenceSince ?? DateTime.UtcNow;
                    _wdEvidenceSince = evidenceSince;
                    silent = (DateTime.UtcNow - evidenceSince).TotalSeconds;
                    // Клавиатура — признак слабый: нажатия бывают и без перемен на экране
                    // (модификаторы, горячие клавиши, ввод в свёрнутое окно). Без курсора в
                    // кадре ждём дольше, чтобы не пересобирать из-за них.
                    if (!cursorComposed) silent -= KeyboardEvidenceGrace;
                }

                // Ранняя запись в лог: она не чинит захват, но без неё причина эпизода
                // терялась. Пересборка стирает и очередь, и состояние источника, то есть
                // всё, по чему потом можно было бы понять, что именно встало.
                if (silent >= 3 && !_wdSilenceLogged)
                {
                    _wdSilenceLogged = true;
                    string vram = GpuInfo.Usage(cap.D3DDevice) is { } usage
                        ? $"{usage.UsedMb}/{usage.BudgetMb} МБ"
                        : "не читается";
                    string captureName = _captureBackend == CaptureBackend.Wgc ? "WGC" : "DDA";
                    Log.Warn("Engine", $"Захват молчит {silent:F1} с: backend {captureName}, " +
                                       $"цель {(target is { } captureTarget ? $"окно 0x{captureTarget.Hwnd:X}/r{captureTarget.Revision}" : "рабочий стол")}, " +
                                       $"получено всего {received}, темп до тишины {_wdLastRate:F0} кадр/с, " +
                                       $"очередь энкодера {_pipeline.Encoder?.QueueDepth ?? -1}, " +
                                       $"видеопамять {vram}; пересборка через {rebuildAfter - silent:F1} с");
                }

                if (silent < rebuildAfter) return;

                _wdLastActivity = DateTime.UtcNow;
                _wdSilenceLogged = false;
                _wdEvidenceSince = null;
                if (!_wdEpisodeLogged)
                {
                    _wdEpisodeLogged = true;
                    Log.Warn("Engine", $"Захват молчит >{rebuildAfter:F0} сек — пересобираю видеоконвейер");
                }
                long generation = Interlocked.Read(ref _captureGeneration);
                var stalled = new InvalidOperationException(
                    $"WGC не присылает кадры больше {rebuildAfter:F0} секунд");
                OnCaptureFailed(new CaptureFailure(
                    CaptureFailureKind.BackendStalled,
                    stalled,
                    "WGC: поток кадров остановился",
                    generation,
                    target?.Revision ?? 0), generation);
            }
            catch (Exception ex)
            {
                // Сторож не имеет права ронять запись: исключение в колбэке
                // таймера — это необработанное исключение процесса, и клип
                // теряется вместе с ним (так уже было при нехватке памяти).
                Log.Error("Engine", $"Сторож захвата упал: {ex.Message}");
            }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Захватить право на однократный переход в терминальную блокировку.</summary>
    private bool TryBeginCaptureBlock(long generation)
    {
        if (generation != Interlocked.Read(ref _captureGeneration)) return false;
        return Interlocked.CompareExchange(ref _captureBlockRequested, 1, 0) == 0;
    }

    /// <summary>
    /// После подтверждённого зависания потока DDA: остановить конвейер с
    /// сохранением RAM-повтора и выйти в терминальное состояние. Работаем в
    /// фоне: StopLocked ждёт поток захвата до таймаута, а сторож не имеет права
    /// занимать себя или поток интерфейса этим ожиданием.
    /// </summary>
    private void BlockCaptureAfterDdaHang(long generation)
    {
        try
        {
            lock (_lifecycle)
            {
                if (_stopRequested ||
                    generation != Interlocked.Read(ref _captureGeneration) ||
                    _state is EngineState.Stopped or EngineState.CaptureBlocked) return;
                StopLocked(PipelineStopIntent.CaptureBlocked);
            }
            if (_state == EngineState.CaptureBlocked) NotifyCaptureBlockedOnce();
            else Log.Error("Engine", "Терминальная блокировка после зависания DDA не применилась: " +
                                     $"состояние {_state} изменилось за время остановки");
        }
        catch (Exception ex)
        {
            // Даже если снос конвейера сорвался, честное состояние важнее: буфер
            // остаётся в памяти, а новый DDA всё равно запрещён пометкой выхода.
            Log.Error("Engine", $"Терминальная блокировка после зависания DDA сорвалась: {ex}");
            try
            {
                _captureBlockedReason ??= "поток Desktop Duplication не продвигается";
                SetState(EngineState.CaptureBlocked);
                NotifyCaptureBlockedOnce();
            }
            catch { }
        }
    }
}
