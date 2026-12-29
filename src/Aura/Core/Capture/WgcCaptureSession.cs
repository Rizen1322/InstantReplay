using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Aura.Core.Interop;
using Aura.Core.Logging;

namespace Aura.Core.Capture;

/// <summary>Общий GPU-resident цикл WGC для monitor- и HWND-источников.</summary>
internal sealed class WgcCaptureSession : IScreenCapture
{
    private readonly Func<GraphicsCaptureItem> _createItem;
    private readonly CaptureSurfaceScope _scope;
    private readonly long _targetRevision;
    private readonly string _sourceName;
    private readonly bool _forceCursorDisabled;
    private readonly Func<CaptureCursorUpdate>? _sampleCursor;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly object _sync = new();

    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private volatile GraphicsCaptureSession? _session;
    private int _monitorIndex;
    private int _targetFps;
    private long _generation;
    private volatile bool _prepared;
    private bool _started;
    private volatile bool _borderDisablePending;
    private int _borderRecoveryAttempted;
    private long _minFrameIntervalTicks;
    private long _lastAcceptedTicks;
    /// <summary>Отбор по сетке слотов (эксперимент AURA_CAPTURE_GATE=1); null — по времени.</summary>
    private Encoding.CaptureSlotGate? _slotGate;
    private long _framesReceived;
    private long _framesAccepted;
    private int _callbacksInFlight;
    private int _closedReported;

    public WgcCaptureSession(
        int monitorIndex,
        Func<GraphicsCaptureItem> createItem,
        CaptureSurfaceScope scope,
        long targetRevision,
        string sourceName,
        bool forceCursorDisabled,
        Func<CaptureCursorUpdate>? sampleCursor = null)
    {
        _createItem = createItem ?? throw new ArgumentNullException(nameof(createItem));
        _scope = scope;
        _targetRevision = targetRevision;
        _sourceName = sourceName;
        _forceCursorDisabled = forceCursorDisabled;
        _sampleCursor = sampleCursor;

        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        using var adapter = GpuInfo.OpenAdapterForMonitor(monitorIndex);
        if (adapter is null)
            Log.Warn("Capture", $"Адаптер монитора #{monitorIndex} не определён — беру по умолчанию");

        D3D11.D3D11CreateDevice(
            adapter,
            adapter is null ? DriverType.Hardware : DriverType.Unknown,
            flags,
            levels,
            out ID3D11Device device,
            out _,
            out ID3D11DeviceContext context).CheckError();
        D3DDevice = Aura.Core.Diagnostics.GpuResourceLedger.Track(device, "захват WGC");
        D3DContext = context;

        using var multithread = D3DDevice.QueryInterface<ID3D11Multithread>();
        multithread.SetMultithreadProtected(true);
        GpuPriority.TryRaise(D3DDevice);
        _winrtDevice = CaptureInterop.CreateWinRtDevice(D3DDevice);
    }

    public ID3D11Device D3DDevice { get; }
    public ID3D11DeviceContext D3DContext { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long FramesAccepted => Interlocked.Read(ref _framesAccepted);
    public long InvalidCursorShapes => 0;

    public event Action<CapturedSurface>? FrameArrived;
    public event Action<CaptureFailure>? Failed;

    public void Prepare(int monitorIndex, int targetFps, bool captureCursor, long generation)
    {
        lock (_sync)
        {
            StopInternal();
            if (!StopCompleted) throw new InvalidOperationException("Предыдущий колбэк WGC не завершился");
            _monitorIndex = monitorIndex;
            _targetFps = targetFps;
            _generation = generation;
            _prepared = false;
            _started = false;
            _borderDisablePending = false;
            Interlocked.Exchange(ref _borderRecoveryAttempted, 0);
            _minFrameIntervalTicks = targetFps > 0 ? 10_000_000L / targetFps : 0;
            _lastAcceptedTicks = 0;
            _slotGate = Encoding.CaptureGate.UsesSlotGate && targetFps > 0 ? new Encoding.CaptureSlotGate(targetFps, Encoding.CaptureGate.PerSlot) : null;
            Interlocked.Exchange(ref _framesReceived, 0);
            Interlocked.Exchange(ref _framesAccepted, 0);
            Interlocked.Exchange(ref _closedReported, 0);

            _item = _createItem();
            _item.Closed += OnItemClosed;
            Width = _item.Size.Width;
            Height = _item.Size.Height;
            if (Width <= 0 || Height <= 0)
                throw new InvalidOperationException($"{_sourceName}: пустой размер {Width}x{Height}");

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                _poolSize = PoolSizeFor(Width, Height),
                _item.Size);
            _framePool.FrameArrived += OnFrameArrived;

            CaptureAccess.EnsureBorderlessAccess();
            _session = _framePool.CreateCaptureSession(_item);
            DisableBorder();
            LimitUpdateRate(targetFps);
            try { _session.IsCursorCaptureEnabled = !_forceCursorDisabled && captureCursor; }
            catch (Exception ex) { Log.Warn("Capture", $"Настройка курсора недоступна: {ex.Message}"); }

            _prepared = true;
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (!_prepared || _session is null)
                throw new InvalidOperationException($"{_sourceName} не подготовлен");
            if (_started)
                throw new InvalidOperationException($"{_sourceName} уже запущен");

            _session.StartCapture();
            _started = true;
            Log.Info("Capture", $"Захват запущен ({_sourceName}): монитор #{_monitorIndex}, " +
                                $"{Width}x{Height}, target {_targetFps} fps");
            LogAdapters(_monitorIndex);
        }
    }

    /// <summary>
    /// Попросить систему не присылать кадры чаще, чем нам нужно.
    ///
    /// ЗАЧЕМ. Отбор по времени в <see cref="DrainFrames"/> отбрасывает лишние кадры
    /// УЖЕ ПОСЛЕ того, как система их сделала: на мониторе 144 или 240 Гц DWM
    /// композитит и копирует вдвое-вчетверо больше кадров, чем попадёт в запись,
    /// и платит за это видеокарта — та самая, на которой в этот момент идёт игра.
    /// MinUpdateInterval переносит ограничение на сторону системы: лишние кадры
    /// просто не делаются.
    ///
    /// Свойство живёт на IGraphicsCaptureSession5 и появилось в Windows 11 22H2.
    /// На Windows 10 обращение к нему отвечает E_NOINTERFACE, поэтому программный
    /// отбор остаётся на месте и работает как раньше — он же страхует и случай,
    /// когда система приняла интервал, но соблюдает его неточно.
    /// </summary>
    private void LimitUpdateRate(int targetFps)
    {
        if (targetFps <= 0 || _session is null) return;
        // Нужен и при CaptureSlotGate: без явного интервала WGC держит свой предел
        // ~16.7 мс, и на 164 Гц отдавал лишь каждый третий импульс — 54.7 кадра/с
        // (замер по счётчику в пикселях, 7 ноября 2026). Половина интервала отдаёт
        // каждый второй импульс, а один кадр на слот выбирает CaptureSlotGate.
        try
        {
            // Просим ПОЛОВИНУ интервала кадра, а не весь.
            //
            // ЗАЧЕМ. DWM отдаёт кадры только на синхроимпульсах монитора. Попроси мы
            // ровно 16.67 мс при 60 fps — на мониторе 144 Гц следующий разрешённый
            // импульс придётся через три периода, 20.8 мс, и запись получила бы 48 кадров
            // в секунду вместо 60 (остальное пейсер закрыл бы дубликатами — рывки). На
            // 120 Гц интервал совпадает с двумя периодами впритык, и любой джиттер
            // выбрасывал бы кадр без замены. С половиной интервала система отдаёт с
            // запасом (на 144 Гц — 72 кадра вместо 144, то есть вдвое меньше работы
            // для DWM), а ровно 60 из них выбирает энкодер по своей сетке слотов.
            // Ниже 60 fps просим четверть: см. EncoderCfrPolicy.CaptureMinIntervalTicks.
            long wanted = Encoding.EncoderCfrPolicy.CaptureMinIntervalTicks(targetFps);
            TimeSpan? accepted = Interop.CaptureInterop.TrySetMinUpdateInterval(
                _session, TimeSpan.FromTicks(wanted));
            if (accepted is { } interval)
            {
                Log.Info("Capture", $"{_sourceName}: система ограничена интервалом " +
                                    $"{interval.TotalMilliseconds:F2} мс (MinUpdateInterval), " +
                                    $"точную частоту {targetFps} кадров/с держит программный отбор");
            }
            else
            {
                Log.Info("Capture", $"{_sourceName}: MinUpdateInterval недоступен — частоту держит программный отбор");
            }
        }
        catch (Exception ex)
        {
            // Ожидаемо на Windows 10 — пишем один раз при подготовке сессии, не в цикле.
            Log.Info("Capture", $"{_sourceName}: MinUpdateInterval не применился ({ex.Message}) — " +
                                "частоту держит программный отбор");
        }
    }

    private void DisableBorder()
    {
        if (!CaptureAccess.IsBorderControlSupported || _session is null) return;

        WgcBorderDisableResult result = WgcBorderPolicy.TryDisableBorder(
            disableOnCurrentSession: () => _session!.IsBorderRequired = false,
            recreateSession: () =>
            {
                GraphicsCaptureSession? previous = _session;
                _session = null;
                previous?.Dispose();
                _session = _framePool!.CreateCaptureSession(_item!);
            },
            sleep: Thread.Sleep);

        if (_session is null)
            _session = _framePool!.CreateCaptureSession(_item!);

        switch (result.Outcome)
        {
            case WgcBorderDisableOutcome.Disabled:
                if (result.Attempts > 1)
                    Log.Info("Capture", $"Рамка записи отключена после ожидания DWM (попытка {result.Attempts}, {result.ElapsedWaitMs} мс)");
                if (!CaptureAccess.BorderlessGranted)
                    Log.Warn("Capture", "Права на захват без рамки нет — рамка записи останется");
                break;

            case WgcBorderDisableOutcome.TransientFailureExhausted:
                _borderDisablePending = true;
                Log.Warn("Capture", $"Не удалось отключить рамку записи после {result.Attempts} попыток ({result.ElapsedWaitMs} мс): {result.LastError?.Message} — попробую снять рамку при приходе кадров");
                break;

            case WgcBorderDisableOutcome.PermanentFailure:
                Log.Warn("Capture", $"Не удалось отключить рамку записи: {result.LastError?.Message}");
                break;
        }
    }

    private bool TryRecoverBorderAfterStart()
    {
        _borderDisablePending = false;
        GraphicsCaptureSession? session = _session;
        if (session is null || !_prepared) return false;

        try
        {
            session.IsBorderRequired = false;
        }
        catch (Exception ex)
        {
            Log.Warn("Capture", $"Рамка записи не отключилась даже после прихода кадров: {ex.Message}");
            return false;
        }

        if (Failed is not { } failed)
        {
            Log.Info("Capture", "Рамка записи отключена после прихода кадров");
            return false;
        }

        Log.Info("Capture", "DWM восстановился после старта — пересобираю WGC для гарантированного снятия рамки");
        failed.Invoke(new CaptureFailure(
            CaptureFailureKind.CaptureFormatChanged,
            new InvalidOperationException("Повторное отключение рамки записи после восстановления DWM"),
            $"{_sourceName}: снятие рамки после восстановления DWM",
            _generation,
            _targetRevision));
        return true;
    }

    private int _poolSize;

    private int PoolSizeFor(int width, int height)
    {
        // Под тяжёлой игрой (RE4, 3D 87%) наша копия из буфера выполняется через
        // 57–82 мс (пик 365): она ждёт и готовность кадра у DWM, и нашу очередь. При
        // трёх буферах WGC пропускал кадры: 66% уникальных по пикселям; при шести —
        // 76–80% (7 ноября 2026). Отдельное устройство для копий и приоритет +7 не
        // помогли: 66–70%. Двенадцать буферов на 4K — 400 МБ, и после заминки система
        // выдавала пачку устаревших кадров.
        int generous = 6;
        if (GpuInfo.Usage(D3DDevice) is not { } vram || vram.BudgetMb <= 0) return generous;

        long frameMb = Math.Max((long)Math.Max(width, 1) * height * 4 >> 20, 1);
        int affordable = (int)Math.Max(2, vram.BudgetMb / 10 / frameMb);
        int chosen = Math.Min(generous, affordable);
        if (chosen < generous)
            Log.Warn("Capture", $"Видеопамяти мало (бюджет {vram.BudgetMb} МБ) — " +
                                $"беру {chosen} буферов вместо {generous}");
        return chosen;
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        Interlocked.Increment(ref _callbacksInFlight);
        try
        {
            if (_prepared) DrainFrames(sender);
        }
        catch (CaptureFrameSizeMismatchException ex)
        {
            Log.Warn("Capture", $"{_sourceName}: изменился размер кадра ({ex.Message})");
            Failed?.Invoke(new CaptureFailure(
                CaptureFailureKind.CaptureFormatChanged,
                ex,
                $"{_sourceName}: изменился размер источника",
                _generation,
                _targetRevision));
        }
        catch (Exception ex) when (DeviceLoss.IsDeviceLost(ex))
        {
            Log.Warn("Capture", $"{_sourceName}: потеряно устройство ({ex.Message})");
            Failed?.Invoke(new CaptureFailure(
                CaptureFailureKind.DeviceLost,
                ex,
                $"{_sourceName}: потеряно GPU-устройство",
                _generation,
                _targetRevision));
        }
        catch (Exception ex)
        {
            Log.Error("Capture", $"{_sourceName}: кадр не обработан: {ex.Message}");
        }
        finally
        {
            if (Interlocked.Decrement(ref _callbacksInFlight) == 0)
                Volatile.Read(ref _pendingCallbacks)?.TrySetResult();
        }
    }

    // В pull-режиме потребитель забирает только последнее изображение. Если
    // WGC уже накопил очередь, не копируем её устаревшую часть на GPU.
    // Ограничиваем цикл размером пула, чтобы не голодал потребитель.
    private Direct3D11CaptureFrame? NextFrame(Direct3D11CaptureFramePool sender)
    {
        var current = sender.TryGetNextFrame();
        if (current is null || !Encoding.PullPacing.Enabled) return current;
        try
        {
            for (int i = 1; i < _poolSize; i++)
            {
                if (current.ContentSize.Width != Width || current.ContentSize.Height != Height) break;
                var newer = sender.TryGetNextFrame();
                if (newer is null) break;
                var older = current;
                current = newer;
                older.Dispose();
                Interlocked.Increment(ref _framesReceived);
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    private void DrainFrames(Direct3D11CaptureFramePool sender)
    {
        while (true)
        {
            using Direct3D11CaptureFrame? frame = NextFrame(sender);
            if (frame is null) return;

            if (frame.ContentSize.Width != Width || frame.ContentSize.Height != Height)
            {
                ResizeFramePool(sender, frame.ContentSize);
                return;
            }

            if (_borderDisablePending &&
                Interlocked.Exchange(ref _borderRecoveryAttempted, 1) == 0 &&
                TryRecoverBorderAfterStart())
                return;

            long ticks = frame.SystemRelativeTime.Ticks;
            Interlocked.Increment(ref _framesReceived);
            RecordArrivalLag(ticks);
            if (Encoding.PullPacing.Enabled)
            {
                // Как у OBS: кадр выбирает тик видеопотока (последний пришедший), а не
                // метка времени. Под тяжёлой игрой метки сбиваются в кучи, и отбор по слоту
                // выбрасывал до 40% настоящих кадров (получено 93/с, принято 55/с, Outlast).
                // Частоту ограничивает MinUpdateInterval.
            }
            else if (_slotGate is { } slotGate)
            {
                // Эксперимент AURA_CAPTURE_GATE=1: не больше двух кадров на слот сетки
                // захвата. Системный MinUpdateInterval — половина слота, второй кадр
                // слота он пропускает (см. LimitUpdateRate).
                if (!slotGate.Admit(ticks)) continue;
                _lastAcceptedTicks = ticks;
            }
            else if (_minFrameIntervalTicks > 0)
            {
                // Слот сетки выбирает энкодер, здесь только предел в два кадра на слот:
                // см. EncoderCfrPolicy.CaptureTooSoon
                if (Encoding.EncoderCfrPolicy.CaptureTooSoon(ticks, _lastAcceptedTicks, _targetFps)) continue;
                _lastAcceptedTicks = ticks;
            }

            Interlocked.Increment(ref _framesAccepted);
            using var texture = CaptureInterop.GetTexture(frame.Surface);
            CaptureCursorUpdate cursor = _sampleCursor?.Invoke() ??
                (_forceCursorDisabled
                ? new CaptureCursorUpdate(
                    CaptureCursorMode.Separate,
                    HasPosition: false,
                    Visible: false,
                    X: 0,
                    Y: 0,
                    Shape: null)
                : CaptureCursorUpdate.SystemComposed);
            FrameArrived?.Invoke(new CapturedSurface(
                texture,
                ticks,
                _generation,
                cursor,
                _scope,
                _targetRevision));
            _copyProbe.Track(D3DDevice, D3DContext, _sourceName, "копия кадра WGC");
        }
    }

    // Буфер WGC вернётся системе, только когда видеокарта выполнит нашу копию из него.
    // Если копия ждёт долго, а пул из 2–3 буферов занят, система пропускает кадры.
    private readonly CompletionProbe _copyProbe = new();

    /// <summary>Сколько проходит от постановки команд в очередь до их выполнения на GPU.</summary>
    private sealed class CompletionProbe
    {
        private readonly Queue<(ID3D11Query Query, long Issued)> _pending = new();
        private readonly Stack<ID3D11Query> _free = new();
        private long _sum, _max, _count;
        private int _pendingMax;

        public void Track(ID3D11Device device, ID3D11DeviceContext context, string source, string what)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            while (_pending.TryPeek(out var head) &&
                   context.GetData(head.Query, IntPtr.Zero, 0, AsyncGetDataFlags.DoNotFlush) == SharpGen.Runtime.Result.Ok)
            {
                _pending.Dequeue();
                _free.Push(head.Query);
                long lag = now - head.Issued;
                _sum += lag; _count++;
                if (lag > _max) _max = lag;
            }
            if (_pending.Count > _pendingMax) _pendingMax = _pending.Count;
            if (_pending.Count >= 32) return;   // видеокарта стоит: не плодим запросы

            var query = _free.Count > 0 ? _free.Pop() : device.CreateQuery(new QueryDescription(QueryType.Event));
            context.End(query);
            _pending.Enqueue((query, now));

            if (_count >= 1800)
            {
                double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Log.Info("Capture", $"{source}: {what} выполнена на GPU в среднем через " +
                                    $"{_sum * f / _count:F1} мс (пик {_max * f:F1}), невыполненных до {_pendingMax}");
                _sum = _max = _count = 0;
                _pendingMax = 0;
            }
        }

        public void Dispose()
        {
            while (_pending.TryDequeue(out var p)) p.Query.Dispose();
            while (_free.TryPop(out var f)) f.Dispose();
        }
    }

    // Насколько поздно кадр приходит к нам относительно своей метки времени. Под
    // тяжёлой игрой система может собирать кадр для захвата с запаздыванием; если
    // метка отражает это позднее время, видео в записи отстаёт от звука.
    private long _lagSum, _lagMax, _lagCount;

    private void RecordArrivalLag(long ticks)
    {
        long now = (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
                          (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
        long lag = now - ticks;
        _lagSum += lag; _lagCount++;
        if (lag > _lagMax) _lagMax = lag;
        if (_lagCount >= 3600)
        {
            Log.Info("Capture", $"{_sourceName}: кадр приходит через {_lagSum / _lagCount / 10_000.0:F1} мс " +
                                $"после своей метки (пик {_lagMax / 10_000.0:F1} мс)");
            _lagSum = _lagMax = _lagCount = 0;
        }
    }

    private void ResizeFramePool(Direct3D11CaptureFramePool sender, SizeInt32 size)
    {
        int count = size.Width > 0 && size.Height > 0 ? PoolSizeFor(size.Width, size.Height) : _poolSize;
        ApplyFrameSize(size.Width, size.Height, count, () => sender.Recreate(
            _winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, count, size));
    }

    private void ApplyFrameSize(int width, int height, int count, Action recreate)
    {
        int previousWidth = Width, previousHeight = Height;
        // При исключении остаётся прежний формат. Следующий кадр того же
        // нового размера снова попадёт в ResizeFramePool, а не в старый конвейер.
        if (width > 0 && height > 0)
        {
            recreate();
            _poolSize = count;
        }
        Width = width;
        Height = height;
        ReportFormatChange(previousWidth, previousHeight);
    }

    private void ReportFormatChange(int previousWidth, int previousHeight)
    {
        var error = new InvalidOperationException(
            $"Размер источника изменился: {previousWidth}x{previousHeight} → {Width}x{Height}");
        Log.Warn("Capture", $"{_sourceName}: {error.Message} — пересобираю видеоконвейер");
        Failed?.Invoke(new CaptureFailure(
            CaptureFailureKind.CaptureFormatChanged,
            error,
            $"{_sourceName}: изменился размер источника",
            _generation,
            _targetRevision));
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        if (!_prepared || Interlocked.Exchange(ref _closedReported, 1) != 0) return;
        var error = new InvalidOperationException($"{_sourceName}: GraphicsCaptureItem закрыт");
        Log.Warn("Capture", error.Message);
        Failed?.Invoke(new CaptureFailure(
            CaptureFailureKind.CaptureTargetClosed,
            error,
            $"{_sourceName}: источник захвата закрыт",
            _generation,
            _targetRevision));
    }

    private void LogAdapters(int monitorIndex)
    {
        var used = GpuInfo.Of(D3DDevice);
        var owner = GpuInfo.ForMonitor(monitorIndex);
        Log.Info("Capture", $"Адаптер захвата: {used?.ToString() ?? "неизвестен"}; " +
                            $"монитор #{monitorIndex} на: {owner?.ToString() ?? "неизвестен"}");
        if (used is { } actual && owner is { } expected && actual.Luid != expected.Luid)
            Log.Warn("Capture", "Захват идёт не с адаптера выбранного монитора");
        if (GpuInfo.Usage(D3DDevice) is { } usage)
            Log.Info("Capture", $"Видеопамять при старте: занято {usage.UsedMb} из {usage.BudgetMb} МБ бюджета");
    }

    public void Stop()
    {
        lock (_sync) StopInternal();
    }

    private void StopInternal()
    {
        if (!StopCompleted) return;
        _pendingCallbacks = null;
        _prepared = false;
        _started = false;
        _borderDisablePending = false;
        Interlocked.Exchange(ref _borderRecoveryAttempted, 0);
        if (_framePool is not null) _framePool.FrameArrived -= OnFrameArrived;
        if (_item is not null) _item.Closed -= OnItemClosed;
        _item = null;

        // Сначала дожидаемся колбэка, и только потом закрываем пул кадров: закрытие
        // пула ждёт колбэк БЕЗ ограничения. Если колбэк завис (видеокарта или драйвер
        // встали на копии кадра), закрытие вешало весь снос конвейера под замком
        // жизненного цикла, а с ним и приложение. До выхода колбэка держим
        // ссылки на пул и сессию и не вызываем их Dispose.
        long deadline = Environment.TickCount64 + 2000;
        while (Volatile.Read(ref _callbacksInFlight) > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(1);
        if (Volatile.Read(ref _callbacksInFlight) > 0)
        {
            Log.Warn("Capture", $"Колбэк {_sourceName} не завершился за 2 секунды — пул кадров оставлен, чтобы не повиснуть");
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _pendingCallbacks, pending);
            // Последний колбэк мог выйти, пока устанавливали уведомление.
            if (Volatile.Read(ref _callbacksInFlight) == 0) pending.TrySetResult();
            return;
        }

        _session?.Dispose();
        _copyProbe.Dispose();
        _session = null;
        _framePool?.Dispose();
        _framePool = null;
    }

    /// <summary>Колбэк завис, и объекты захвата брошены: устройство под ним освобождать нельзя.</summary>
    private TaskCompletionSource? _pendingCallbacks;
    public Task? PendingStop => _pendingCallbacks?.Task;
    public bool StopCompleted => PendingStop?.IsCompletedSuccessfully != false;

    public void Dispose()
    {
        Stop();
        if (!StopCompleted) return;   // висящий колбэк ещё держит устройство
        _winrtDevice.Dispose();
        D3DContext.Dispose();
        D3DDevice.Dispose();
    }
}
