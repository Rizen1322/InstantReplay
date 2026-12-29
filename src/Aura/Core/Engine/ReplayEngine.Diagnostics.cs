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

    // Раз в минуту — здоровье конвейера в лог: по этим цифрам видно, ГДЕ теряются
    // кадры (дропы очереди = не успевает энкодер; низкий submit = не успевает захват).
    private System.Threading.Timer? _statsTimer;
    private long _lastSkippedBeforeConvert;
    private long _lastSkippedSameSlot;
    private long _lastSubmitted, _lastEncoded, _lastDropped, _lastDiscardedDuplicates,
                 _lastSuppressedDuplicates, _lastDuplicated, _lastReceived, _lastAccepted;
    private long _lastRequests, _lastPacerBlocked;
    private long _lastProcessed;
    private (long Pipeline, long? Adapter)? _statsOwner;
    private volatile bool _closingStats;

    private void StartStatsTimer()
    {
        _statsTimer?.Dispose();
        var session = _pipeline;
        // Предыдущий отчёт может ещё раскладывать память после тайм-аута
        // StopTimer. Не закрываем его PDH-запрос под ним и не задерживаем старт.
        if (Monitor.TryEnter(_statsSync))
        {
            try { if (!_closingStats) BeginStatsWindow(session); }
            finally { FinishStatsAccess(); }
        }
        _statsTimer = new System.Threading.Timer(_ => { Capture.ProcessQos.Ensure(); DumpStats("за минуту", session); },
            null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private void BeginStatsWindow(PipelineSession session, bool deferred = false)
    {
        _statsOwner = (session.Id, session.EncoderAdapter?.Luid);
        _lastSubmitted = _lastEncoded = _lastDropped = _lastDiscardedDuplicates =
            _lastSuppressedDuplicates = _lastDuplicated = _lastReceived = _lastAccepted = 0;
        _lastRequests = _lastPacerBlocked = _lastSkippedBeforeConvert = _lastSkippedSameSlot = 0;
        _lastProcessed = _lastNoSlot = _lastLate = 0;
        // При отложенном сбросе счётчики уже содержат кадры с начала новой
        // сессии. Отсчёт от запоздавшего тика завысил бы FPS в следующем окне.
        _statsWindowStart = deferred ? session.StartedUtc : DateTime.UtcNow;
        // Проценты считаются между двумя опросами. Даже при возврате на
        // прежнюю карту не включаем в первый интервал паузу между сессиями.
        _gpuLoad?.Dispose();
        _gpuLoad = session.EncoderAdapter is null ? null : new Hardware.GpuEngineLoad();
    }

    private DateTime _statsWindowStart = DateTime.UtcNow;

    /// <summary>
    /// Счётчики конвейера с прошлой выгрузки в лог. Зовётся раз в минуту, а ещё
    /// при сохранении повтора и остановке буфера: короткие сеансы (записал 20 секунд,
    /// сохранил, выключил) до минутного тика не доживали, и разбирать провал fps
    /// было не по чему.
    /// </summary>
    private Aura.Core.Hardware.GpuEngineLoad? _gpuLoad;

    private (long Pipeline, long Adapter)? _hagsAdvised;

    /// <summary>
    /// Запись проседает, потому что игра забрала видеокарту, а поднять Aura выше
    /// игры мешает включённый HAGS (см. App.RaiseGpuPriority). Один раз за
    /// сессию пишем в лог, только если HAGS подтверждён на карте кодировщика.
    /// </summary>
    private void AdviseHagsIfStarved(PipelineSession session, long? adapter, FreezeStats freezes,
        (double Graphics, double Encode)? gpu)
    {
        if (gpu is not { } load || load.Graphics < 85 || freezes.Over100 < 10 ||
            adapter is not long luid || _hagsAdvised == (session.Id, luid)) return;
        if (Aura.Core.Hardware.GpuScheduling.HagsEnabled(luid) != true) return;
        if (_pipeline != session || session.EncoderAdapter?.Luid != luid) return;
        _hagsAdvised = (session.Id, luid);
        Log.Warn("Engine", $"Игра заняла видеокарту на {load.Graphics:F0}%, стоп-кадров дольше 100 мс за минуту: " +
                           $"{freezes.Over100}. Включён HAGS, поэтому Aura не может встать в очередь впереди игры");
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
        long recovered = Interlocked.Exchange(ref enc.PullRecoveredWindow, 0);
        long catchUp = Interlocked.Exchange(ref enc.PullCatchUpRepeatWindow, 0);
        long skipped = Interlocked.Exchange(ref enc.PullSkippedWindow, 0);
        long streak = Interlocked.Exchange(ref enc.PullMaxRepeatStreak, 0);
        long age = Interlocked.Exchange(ref enc.PullMaxSlotAgeTicks, 0);
        return $"; pull: кандидатов {candidates}, свежих {fresh}, перекрыто {Math.Max(0, candidates - fresh)}, " +
               $"повторов {repeats}, пропущено слотов {skipped}, повторов подряд до {streak}, " +
               $"возраст кадра до {age / 10_000.0:F0} мс, получено при повторной выборке {recovered}, повторов при отставании {catchUp}";
    }

    private void DumpStats(string label, PipelineSession? expected = null)
    {
        if (!Monitor.TryEnter(_statsSync)) return;
        try
        {
            var session = _pipeline;
            if (_closingStats || (expected is not null && session != expected)) return;
            long? adapter = session.EncoderAdapter?.Luid;
            if (_statsOwner != (session.Id, adapter))
            {
                if (session.Encoder is not null) BeginStatsWindow(session, deferred: true);
                return;
            }
            DumpStatsCore(label, session, adapter);
        }
        catch (Exception ex) { Log.Warn("Engine", $"Статистика {label}: {ex.Message}"); }
        finally { FinishStatsAccess(); }
    }

    private void DumpStatsCore(string label, PipelineSession session, long? adapter)
    {
        ExpireRescued(force: false);
        var enc = session.Encoder;
        var cap = session.Capture;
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
        long processed = Interlocked.Read(ref session.FramesProcessed);
        string captureName = cap is MinecraftGameCaptureSource hybrid
            ? $"OpenGL+монитор/{hybrid.RouteLabel} (накоплено отдельно: монитор {hybrid.MonitorFrames}, игра {hybrid.GameFrames})"
            : _captureBackend == CaptureBackend.Wgc ? "WGC" : "DDA";
        Log.Info("Engine", $"Конвейер {label} ({seconds:F0} с): {captureName} {rcv - _lastReceived}/{acc - _lastAccepted} " +
            $"(получено/принято), захвачено {s - _lastSubmitted}, " +
            $"дубликатов {dup - _lastDuplicated}, закодировано {e - _lastEncoded}, " +
            $"дропнуто реальных {d - _lastDropped}, убрано старых дублей " +
            $"{discardedDuplicates - _lastDiscardedDuplicates}, подавлено дублей " +
            $"{suppressedDuplicates - _lastSuppressedDuplicates} " +
            $"(буфер {(int)BufferedDuration.TotalSeconds} сек) | " +
            $"fps: {captureName} {(rcv - _lastReceived) / seconds:F1}, подано {(s - _lastSubmitted + dup - _lastDuplicated) / seconds:F1}, " +
            $"закодировано {(e - _lastEncoded) / seconds:F1}, обработано {(processed - _lastProcessed) / seconds:F1}, запросов MFT {(req - _lastRequests) / seconds:F1}" +
            $", пресет {enc.QualityPreset}, кадров внутри MFT до {Interlocked.Exchange(ref enc.MaxInFlight, 0)}" +
            (blocked > _lastPacerBlocked ? $"; пейсер молчал {blocked - _lastPacerBlocked} раз (давление очереди/MFT)" : "") +
            (skipped > _lastSkippedBeforeConvert
                ? $"; попыток при занятой очереди до преобразования {skipped - _lastSkippedBeforeConvert}"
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

        // Видеопамять: превышение бюджета означает вытеснение текстур в оперативную
        // память через шину, и тогда застревает всё, что трогает GPU — и захват, и
        // кодирование разом. По одним лишь fps эту причину от прочих не отличить.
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
        var gpuLoad = _gpuLoad?.Sample(adapter);
        if (_pipeline != session || session.EncoderAdapter?.Luid != adapter) return;
        Log.Info("Engine", $"Плавность: {freezes}; очередь энкодера до {queue.MaxDepth} кадров, самый старый ждал {queue.MaxAgeMs:F0} мс" +
                           (gpuLoad is { } g ? $"; загрузка GPU: 3D {g.Graphics:F0}%, Video Encode {g.Encode:F0}%" : ""));
        AdviseHagsIfStarved(session, adapter, freezes, gpuLoad);
        if (submitLatency.Count > 0)
            Log.Info("Engine", $"NVENC: отправка кадра {submitLatency}; до выхода {encodeLatency} " +
                               "(с B-кадрами 30–50 мс это буферизация, не перегруз)" +
                               (enc.NvencLoadLevel is { Length: > 0 } level ? $"; ступень «{level}»" : ""));

        string probe = Diagnostics.PipelineProbe.TakeReport();
        if (probe.Length > 0) Log.Info("Engine", probe);

        string gpu = session.GpuTimer?.TakeReport() ?? "";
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
    /// дескрипторы висели до конца процесса. При тайм-ауте остановки
    /// минутного таймера свой запрос отпустит последний обработчик.
    /// </summary>
    private void DisposeDiagnostics()
    {
        _closingStats = true;
        TryReleaseStatsCounter();
        ReleaseCounter(_wdOurGpu);
        _wdOurGpu = null;
        ReleaseCounter(_wdAllGraphics);
        _wdAllGraphics = null;
        _wdSilentOurGpu = _wdSilentGraphics = default;
    }

    private void FinishStatsAccess()
    {
        Monitor.Exit(_statsSync);
        if (_closingStats) TryReleaseStatsCounter();
    }

    private void TryReleaseStatsCounter()
    {
        if (!Monitor.TryEnter(_statsSync)) return;
        try { ReleaseCounter(Interlocked.Exchange(ref _gpuLoad, null)); }
        finally { Monitor.Exit(_statsSync); }
    }

    private static void ReleaseCounter(IDisposable? counter)
    {
        try { counter?.Dispose(); }
        catch (Exception ex) { Log.Warn("GPU", $"Освобождение {counter?.GetType().Name}: {ex.Message}"); }
    }

    // К моменту остановки нативная арена уже освобождена. После быстрой смены
    // режима не запускаем принудительное уплотнение LOH поверх нового захвата.
    private void ReleaseMemoryAfterStop(long generation)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _ = CompactAfterIdleAsync(generation);
    }

    private async Task CompactAfterIdleAsync(long generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        if (!Monitor.TryEnter(_lifecycle)) return;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _state != EngineState.Stopped ||
                generation != Interlocked.Read(ref _captureGeneration)) return;

            System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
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
        finally { Monitor.Exit(_lifecycle); }
    }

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
        catch (Exception ex) { Log.Warn("Memory", $"Не прочитаны счётчики процесса: {ex.Message}"); }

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
            string allocation = v.OnDisk
                ? $"файл {Mb(v.ReservedAddressBytes)}, оценка рабочего набора " +
                  (v.ResidentBytes < 0 ? "недоступна" : $"≈{Mb(v.ResidentBytes)}") +
                  $", сбросов в очереди {v.FlushBacklog}, ошибок сброса {v.FlushErrors}, выгрузки {v.UnlockErrors}"
                : $"в RAM выдано {Mb(v.ResidentBytes)} ({v.ResidentChunks} блоков), " +
                  $"резерв адресов {Mb(v.ReservedAddressBytes)}";
            int seconds = (int)(_videoBuffer.MaxDurationTicks / 10_000_000);
            Log.Info("Memory",
                $"Повтор: кадры {Mb(v.PayloadBytes)} (из них последние {seconds} с — {Mb(v.NeededBytes)}, " +
                $"запас сверх длины {Mb(v.PayloadBytes - v.NeededBytes)}), с довесками кольца {Mb(v.UsedBytes)}, " +
                $"у сохраняемого снимка {Mb(v.SnapshotBytes)}; " +
                $"{allocation}; удерживается старыми аренами {Mb(NativeArenaStorage.RetiredBytes)}; " +
                $"пакетов {v.Packets}, ключевых {v.Keyframes}, мест в кольце записей {v.RingSlots}. " +
                $"Звук: занято {Mb(_audioBuffer.TotalBytes)} из выделенных {Mb(_audioBuffer.CapacityBytes)}");

            Log.Info("Memory", $"Медиаданные: все RAM-арены {Mb(NativeArenaStorage.AllBytes)}, " +
                $"очередь записи {Mb(_recorder?.QueuedBytes ?? 0)}, снимки AAC {Mb(Interlocked.Read(ref _queuedAudioBytes))}, " +
                $"общие пакеты AAC прежних форматов {Mb(_historyAudio.Total)}, " +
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
            catch (Exception ex) { Log.Warn("Memory", $"Недоступна статистика потоков и дескрипторов: {ex.Message}"); }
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
    private long _probeRecv, _probeEnc, _probeReq, _probeDrop, _probeDup, _probeReal;
    private long _probeLastTimestamp;
    private int _probeRunning;
    private bool _probeEpisode;
    private int _probeQuiet;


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
        if (_pipeline.EncoderAdapter is { } adapter)
            _adapterLoad = new Hardware.GpuEngineLoad(adapter.Luid);
        // Пока запускались звук и счётчики PDH, видеопоток уже мог выдать кадры.
        _pipeline.CapturePublishTime.Take();
        _pipeline.GpuTimer?.TakePoolCopyTime();
        _pipeline.Encoder?.TakeQueuePerformance();
        _performanceEncoded = _pipeline.Encoder is { } encoder ? Interlocked.Read(ref encoder.FramesEncoded) : 0;
        _performanceStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _captureHealth.BeginSession();
        _probeRefreshHz = MonitorLayout.RefreshRateFor(_pipelineMonitorIndex);
        _probeEpisode = false;
        _probeQuiet = 0;
        _probeRecv = _probeEnc = _probeReq = _probeDrop = _probeDup = _probeReal = 0;
        _probeLastTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        Volatile.Write(ref _probeRunning, 0);
        _probeTimer?.Dispose();
        _probeTimer = new System.Threading.Timer(_ => Probe(), null,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private int _probeRefreshHz;

    private void Probe()
    {
        // System.Threading.Timer допускает reentrancy: под нагрузкой следующий tick
        // может прийти до завершения предыдущего и дважды сдвинуть общие счётчики.
        if (Interlocked.CompareExchange(ref _probeRunning, 1, 0) != 0) return;
        try { ProbeCore(); }
        catch (Exception ex) { Log.Warn("Performance", $"Замеры захвата: {ex.Message}"); }
        finally { Volatile.Write(ref _probeRunning, 0); }
    }

    private void ProbeCore()
    {
        var cap = _pipeline.Capture;
        var enc = _pipeline.Encoder;
        long generation = Interlocked.Read(ref _captureGeneration);
        CaptureBackend backend = _captureBackend;
        if (cap is null || enc is null || !_pipelineOpen || _stopRequested) return;

        // Длину окна меряем ПЕРВЫМ делом и на слишком коротком окне выходим,
        // НЕ тронув ни одного счётчика: иначе приращения этого миллисекундного
        // огрызка пропали бы из следующего, честного замера (см. ProbeMinWindowSeconds).
        long sampleTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        double sampleSeconds = (sampleTimestamp - _probeLastTimestamp) /
                               (double)System.Diagnostics.Stopwatch.Frequency;
        if (sampleSeconds < ProbeMinWindowSeconds) return;
        _probeLastTimestamp = sampleTimestamp;

        long recv = cap.FramesReceived, encoded = enc.FramesEncoded, real = enc.FramesSubmitted;
        long req = enc.InputRequests, drop = enc.FramesDroppedRealQueue, dup = enc.FramesDuplicated;

        long dRecv = recv - _probeRecv, dEnc = encoded - _probeEnc, dReq = req - _probeReq;
        long dDrop = drop - _probeDrop, dDup = dup - _probeDup;
        _probeRecv = recv; _probeEnc = encoded; _probeReq = req; _probeDrop = drop; _probeDup = dup;

        static long PerSecond(long delta, double seconds) =>
            (long)Math.Round(Math.Max(0, delta) / seconds);
        long fpsRecv = PerSecond(dRecv, sampleSeconds);
        long fpsEnc = PerSecond(dEnc, sampleSeconds);
        long fpsReal = PerSecond(real - _probeReal, sampleSeconds);
        _probeReal = real;
        long fpsReq = PerSecond(dReq, sampleSeconds);
        long fpsDrop = PerSecond(dDrop, sampleSeconds);
        long fpsDup = PerSecond(dDup, sampleSeconds);

        if (System.Diagnostics.Stopwatch.GetElapsedTime(_performanceStart, sampleTimestamp).TotalSeconds >= 4.9)
            TryLogPerformance(sampleTimestamp);

        bool gameForeground = _gameCaptureRecovery.Target is not null &&
                              SystemIntegration.DesktopSession.IsDefaultInputDesktop();
        var health = _captureHealth.Observe(new CaptureHealthSample(
                backend,
                enc.Fps,
                (int)Math.Clamp(fpsRecv, 0, int.MaxValue),
                (int)Math.Clamp(fpsEnc, 0, int.MaxValue),
                (int)Math.Clamp(fpsDup, 0, int.MaxValue),
                gameForeground,
                DateTimeOffset.UtcNow - _pipelineStartedAt) { RefreshHz = _probeRefreshHz },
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
        bool bad = FreezeStats.OutputSlow(dEnc / sampleSeconds, enc.Fps);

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

        var rates = new ProbeRates(fpsRecv, fpsEnc, fpsReal, fpsReq, fpsDrop, fpsDup);
        LogCaptureEpisode(cap, enc, backend, generation, sampleTimestamp, rates);
    }

    private readonly record struct ProbeRates(long Received, long Encoded, long Submitted, long Requested,
        long Dropped, long Duplicated);

    private void LogCaptureEpisode(IScreenCapture cap, VideoEncoder enc, CaptureBackend backend,
        long generation, long sampleTimestamp, ProbeRates rates)
    {
        if (generation != Interlocked.Read(ref _captureGeneration) || !_pipelineOpen) return;
        var (fpsRecv, fpsEnc, fpsReal, fpsReq, fpsDrop, fpsDup) = rates;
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
            captureLabel = minecraft.RouteLabel;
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
        Log.Info("Probe", $"получено {fpsRecv}, подано реальных {fpsReal}, закодировано {fpsEnc}/{enc.Fps}, запросов {fpsReq}, " +
                          $"дублей {fpsDup}, дропов {fpsDrop} | {captureLabel}/gen {broker.Generation}{routeDetails} " +
                          $"target {targetLabel}/quarantine {episode.Quarantines} | " +
                          $"broker {broker.FramesPublished}/drop {broker.FramesDroppedNoSlot}/" +
                          $"reject {broker.FramesRejected}/" +
                          $"age {frameAgeMilliseconds} мс | cursor rev {broker.CursorRevision}/" +
                          $"invalid {broker.InvalidCursorShapes} | DDA storms {_ddaStormCount} | " +
                          $"очередь {enc.QueueDepth}/{enc.MaxQueue} " +
                          $"(пул {enc.PoolSlots}) | VRAM {vram}{pullDetails}");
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
    private Hardware.GpuEngineReading _wdSilentOurGpu, _wdSilentGraphics;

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
        var now = DateTime.UtcNow;
        while (_wdSlowWindows.Count > 0 &&
               (now - _wdSlowWindows.Peek()).TotalSeconds > EncoderStallPolicy.StarvationMemorySeconds)
            _wdSlowWindows.Dequeue();
        var encoder = _pipeline.Encoder;
        long encoded = encoder is null ? EncoderStallPolicy.NoInput : EncoderStallPolicy.Progress(
            Interlocked.Read(ref encoder.FramesSubmitted), Interlocked.Read(ref encoder.FramesEncoded),
            _encodedStreamReady && encoder.HasEncodedKeyframe);
        if (encoder is null || encoded == EncoderStallPolicy.NoInput)
        {
            _wdEncoded = EncoderStallPolicy.NoInput;
            return false;
        }
        if (encoded != _wdEncoded)
        {
            if (_wdEncoded > 0 && EncoderStallPolicy.IsSlow(
                    encoded - _wdEncoded, (now - _wdEncodedAt).TotalSeconds, encoder.Fps))
            {
                // Для порога нужны только последние N отметок. Очередь
                // остаётся ограниченной и при переводе часов назад.
                while (_wdSlowWindows.Count >= EncoderStallPolicy.SlowWindowsForStarvation)
                    _wdSlowWindows.Dequeue();
                _wdSlowWindows.Enqueue(now);
            }
            _wdEncoded = encoded;
            _wdEncodedAt = now;
            if (_wdOurGpu is not null || _wdAllGraphics is not null)
            {
                _wdOurGpu?.Reset();
                _wdAllGraphics?.Reset();
                _wdSilentOurGpu = _wdSilentGraphics = default;
            }
            return false;
        }
        stuck = (now - _wdEncodedAt).TotalSeconds;
        if (stuck >= 1.5) SampleGpuDuringSilence();
        starving = EncoderStallPolicy.IsStarved(_wdSlowWindows.Count, _wdSilentGraphics.AdapterPeak ?? -1);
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
        long? adapter = _pipeline.EncoderAdapter?.Luid;
        _wdSilentOurGpu = _wdSilentOurGpu.Accumulate(_wdOurGpu.Sample(adapter));
        _wdSilentGraphics = _wdSilentGraphics.Accumulate(
            _wdAllGraphics?.Sample(adapter) ?? Hardware.GpuEngineReading.Error);
    }

    private string SilenceGpuReport() =>
        $"GPU Aura на адаптере записи до {_wdSilentOurGpu.Format(_wdSilentOurGpu.AdapterPeak)}, " +
        $"3D адаптера до {_wdSilentGraphics.Format(_wdSilentGraphics.AdapterPeak)}, " +
        $"максимум 3D по системе {_wdSilentGraphics.Format(_wdSilentGraphics.SystemPeak)}";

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
        _wdSilentOurGpu = _wdSilentGraphics = default;
        var pipeline = _pipeline;
        int checking = 0;
        _watchdog = new System.Threading.Timer(_ =>
        {
            // Отдельное состояние для поколения. Долгий запрос драйвера не
            // порождает конкурирующие решения и не блокирует новый таймер.
            if (Interlocked.CompareExchange(ref checking, 1, 0) != 0) return;
            try { CheckCaptureProgress(pipeline, checkCaptureSilence); }
            catch (Exception ex) { Log.Error("Engine", $"Ошибка проверки конвейера #{pipeline.Id}: {ex}"); }
            finally { Volatile.Write(ref checking, 0); }
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private bool IsWatchdogCurrent(PipelineSession pipeline) =>
        ReferenceEquals(_pipeline, pipeline) && _pipelineOpen && !_stopRequested &&
        pipeline.Id == Interlocked.Read(ref _captureGeneration);

    private void CheckCaptureProgress(PipelineSession pipeline, bool checkCaptureSilence)
    {
        if (!IsWatchdogCurrent(pipeline) || pipeline.Capture is not { } cap) return;
        if (ProcessWasFrozen(out double frozenSeconds))
        {
            Log.Warn("Engine", $"Процесс Aura стоял {frozenSeconds:F1} с целиком ({SystemMemory()}). Проверку начинаю заново");
            _wdEncoded = EncoderStallPolicy.NoInput;
            _wdEncodedAt = _wdLastActivity = DateTime.UtcNow;
            return;
        }
        if (CheckDdaProgress(pipeline, cap) || CheckFrameProcessing(pipeline, cap)) return;
        if (EncoderWedged(out double stuck, out bool starving))
        {
            if (IsWatchdogCurrent(pipeline)) RecoverStalledEncoder(pipeline, stuck, starving);
            return;
        }
        if (checkCaptureSilence && IsWatchdogCurrent(pipeline)) CheckSourceSilence(pipeline, cap);
    }

    private bool CheckDdaProgress(PipelineSession pipeline, IScreenCapture cap)
    {
        if (cap is not ICaptureDiagnostics diagnostics ||
            !diagnostics.TryGetDiagnostics(out CaptureDiagnosticsSnapshot dda)) return false;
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
            return true;
        }
        return false;
    }

    private bool CheckFrameProcessing(PipelineSession pipeline, IScreenCapture cap)
    {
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
            return true;
        }
        return false;
    }

    private void RecoverStalledEncoder(PipelineSession pipeline, double stuck, bool starving)
    {
        if (_wdEncoded == EncoderStallPolicy.WaitingForKeyframe)
            Log.Error("Engine", $"Нет первого ключевого кадра {stuck:F1} с при работающем входе");
        // Устройство удалено: это настоящая потеря видеокарты (Windows
        // сбросила её через TDR), а не тишина. Пересборка на новом устройстве.
        if (pipeline.Encoder?.DeviceRemoved() is string removed)
        {
            Log.Error("Engine", $"Энкодер молчит {stuck:F1} с, устройство удалено ({removed}) — пересобираю конвейер");
            long lostGeneration = pipeline.Id;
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
        bool remoteHost = pipeline.Encoder is { RemoteNvenc: true };
        if (pipeline.Encoder is { DirectNvenc: true } wedgedEncoder)
        {
            string nvencTrace = wedgedEncoder.NvencTrace() ?? "";
            if (!IsWatchdogCurrent(pipeline)) return;
            Diagnostics.StallDump.Request("NVENC не выдаёт кадры",
                $"энкодер молчит {stuck:F1} с, голодание: {starving}, хост: {remoteHost}\n{nvencTrace}");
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

        // Новый хост изолирован, для локальных зависших сессий допускаем одну пересборку.
        if (!IsWatchdogCurrent(pipeline)) return;
        if (Interlocked.Increment(ref _wedgeCount) > 1 && !remoteHost)
        {
            Log.Error("Engine", $"Энкодер снова встал ({stuck:F1} с без кадров; {SilenceGpuReport()}) — видеокарта не отвечает, " +
                                "повтор выключаю, чтобы не копить брошенные конвейеры");
            _ = Task.Run(() => StopAfterRepeatedWedge(pipeline));
            return;
        }
        Log.Error("Engine", $"Энкодер не выдал пригодного кадра {stuck:F1} с при живом устройстве " +
                            $"({SilenceGpuReport()}) — " +
                            (starving ? "видеокарту занимает игра, пересобираю конвейер на том же энкодере"
                                      : "взаимная блокировка, пересобираю конвейер"));
        long wedgedGeneration = pipeline.Id;
        // Встал энкодер, а не захват: пересобираем на том же захвате
        OnCaptureFailed(new CaptureFailure(
            CaptureFailureKind.DeviceLost,
            new InvalidOperationException($"энкодер молчит {stuck:F0} с"),
            "конвейер встал",
            wedgedGeneration,
            ActiveCaptureTarget()?.Revision ?? 0), wedgedGeneration);
    }

    private void StopAfterRepeatedWedge(PipelineSession pipeline)
    {
        try
        {
            lock (_lifecycle)
            {
                if (!IsWatchdogCurrent(pipeline)) return;
                Stop();
            }
            ReportWarning(Loc.Text("Запись остановлена: видеокарта перестала отвечать. Перезапустите Aura.",
                                     "Recording stopped because the GPU stopped responding. Restart Aura."));
        }
        catch (Exception ex) { Log.Error("Engine", ex); }
    }

    private void CheckSourceSilence(PipelineSession pipeline, IScreenCapture cap)
    {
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
        var target = ActiveCaptureTarget();
        const double rebuildAfter = 3;
        if (target is null && !HasDesktopActivity(ref silent)) return;

        if (silent >= 3 && !_wdSilenceLogged)
        {
            _wdSilenceLogged = true;
            string vram = GpuInfo.Usage(cap.D3DDevice) is { } usage
                ? $"{usage.UsedMb}/{usage.BudgetMb} МБ"
                : "не читается";
            string captureName = cap is MinecraftGameCaptureSource routed ? routed.RouteLabel : _captureBackend.ToString();
            Log.Warn("Engine", $"Захват молчит {silent:F1} с: backend {captureName}, " +
                               $"цель {(target is { } captureTarget ? $"окно 0x{captureTarget.Hwnd:X}/r{captureTarget.Revision}" : "рабочий стол")}, " +
                               $"получено всего {received}, темп до тишины {_wdLastRate:F0} кадр/с, " +
                               $"очередь энкодера {pipeline.Encoder?.QueueDepth ?? -1}, " +
                               $"видеопамять {vram}, порог пересборки {rebuildAfter:F0} с");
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
        long generation = pipeline.Id;
        string backend = cap is MinecraftGameCaptureSource hybrid ? hybrid.RouteLabel : _captureBackend.ToString();
        var stalled = new InvalidOperationException(
            $"{backend} не присылает кадры больше {rebuildAfter:F0} секунд");
        OnCaptureFailed(new CaptureFailure(
            CaptureFailureKind.BackendStalled,
            stalled,
            $"{backend}: поток кадров остановился",
            generation,
            target?.Revision ?? 0), generation);
    }

    // На неподвижном рабочем столе WGC может законно не отдавать новых кадров.
    // Отсчёт начинается с ввода на выбранном экране, с запасом для клавиатуры.
    private bool HasDesktopActivity(ref double silent)
    {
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
            return false;
        }
        DateTime evidenceSince = _wdEvidenceSince ?? DateTime.UtcNow;
        _wdEvidenceSince = evidenceSince;
        silent = (DateTime.UtcNow - evidenceSince).TotalSeconds;
        // Клавиатура — признак слабый: нажатия бывают и без перемен на экране
        // (модификаторы, горячие клавиши, ввод в свёрнутое окно). Без курсора в
        // кадре ждём дольше, чтобы не пересобирать из-за них.
        if (!cursorComposed) silent -= KeyboardEvidenceGrace;
        return true;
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
            catch (Exception notifyError) { Log.Error("Engine", notifyError); }
        }
    }
}
