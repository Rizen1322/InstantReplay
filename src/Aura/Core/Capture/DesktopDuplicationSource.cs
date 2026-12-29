using Aura.Core.Interop;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Aura.Core.Logging;

namespace Aura.Core.Capture;

/// <summary>
/// Захват экрана через DXGI Desktop Duplication (Windows 8+).
///
/// Зачем при наличии WGC: на Windows 10 система ВСЕГДА рисует жёлтую рамку вокруг
/// захватываемого экрана, а свойства для её отключения там нет (появилось только
/// в Windows 11). Desktop Duplication рамку не рисует вовсе.
///
/// Особенности, учтённые здесь:
/// • Устройство D3D11 создаётся на ТОМ адаптере, которому принадлежит монитор —
///   иначе DuplicateOutput падает с E_INVALIDARG на системах с двумя GPU.
/// • При смене режима/переключении на fullscreen-игру или UAC система рвёт
///   дупликацию (ACCESS_LOST) — пересоздаём её на лету, запись не прерывается.
/// • Аппаратный курсор в кадр не входит (DDA отдаёт его отдельно). Курсор,
///   нарисованный самой игрой, в кадре есть — для записи геймплея это то, что нужно.
/// </summary>
internal sealed class DesktopDuplicationSource : IScreenCapture, ICaptureDiagnostics
{
    private DdaFrameRotator? _rotator;
    public ID3D11Device D3DDevice => _device ?? throw new InvalidOperationException("Захват не запущен");
    public ID3D11DeviceContext D3DContext => _context ?? throw new InvalidOperationException("Захват не запущен");
    public int Width { get; private set; }
    public int Height { get; private set; }

    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long FramesAccepted => Interlocked.Read(ref _framesAccepted);
    public long InvalidCursorShapes => Interlocked.Read(ref _invalidCursorShapes);
    private long _framesReceived, _framesAccepted;
    private long _invalidCursorShapes;

    public event Action<CapturedSurface>? FrameArrived;

    /// <inheritdoc />
    public event Action<CaptureFailure>? Failed;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    /// <summary>LUID адаптера, на котором создано <see cref="_device"/>.</summary>
    private long? _deviceAdapterLuid;
    private IDXGIOutput1? _output;
    private IDXGIOutputDuplication? _duplication;

    private Thread? _thread;
    private int _monitorIndex;
    private string? _monitorIdentity;
    public DesktopDuplicationSource() { }
    internal DesktopDuplicationSource(string? monitorIdentity) => _monitorIdentity = monitorIdentity;
    private int _targetFps;
    private long _generation;
    private bool _captureCursor;
    private bool _prepared;
    private int _resetCursorOnNextFrame;
    private readonly HashSet<string> _cursorValidationWarnings = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    private long _minFrameIntervalTicks;
    private long _lastAcceptedTicks;
    private long _lastImageTicks;
    private bool _firstFrameSinceStart;
    /// <summary>Отбор по сетке слотов (эксперимент AURA_CAPTURE_GATE=1); null — по времени.</summary>
    private Encoding.CaptureSlotGate? _slotGate;
    private readonly DdaCursorTracker _cursorTracker = new();
    /// <summary>Видимость из последнего обновления указателя от DDA (см. DdaCursorVisibility.Resolve).</summary>
    private bool _lastDdaVisible;
    private readonly DdaLifecycleMonitor _lifecycle = new(
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(2),
        stormThreshold: 3);

    // ---------------- Диагностический снимок ----------------
    //
    // Публикуется целиком через seqlock: читатель (сторож) не берёт ни одного
    // замка захвата и не вызывает D3D/DXGI, поэтому не может повиснуть на том
    // же замке, что и поток, который он инспектирует. Все поля снимка относятся
    // к одному моменту, а не собираются читателем по одному из разных.
    private readonly object _diagnosticsSync = new();
    private long _diagnosticsSequence;
    private DdaCapturePhase _diagPhase = DdaCapturePhase.None;
    private long _diagPhaseSinceQpc;
    private long _diagLoopSequence;
    private long _diagLastLoopProgressQpc;
    private int _diagLastHResult;
    private int _diagManagedThreadId;
    private uint _diagNativeThreadId;

    private int _publishedPhase;
    private long _publishedPhaseSinceQpc;
    private long _publishedLoopSequence;
    private long _publishedLastLoopProgressQpc;
    private long _publishedFramesReceived;
    private long _publishedFramesAccepted;
    private int _publishedLastHResult;
    private int _publishedManagedThreadId;
    private uint _publishedNativeThreadId;
    private long _publishedGeneration;
    private string? _publishedMonitorDeviceId;
    private long _publishedAtQpc;

    private static long QpcNow() => System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>
    /// Диагностический стенд (только для проверок): имя фазы, в которой поток
    /// захвата должен замереть навсегда. Задаётся self-check'ом через reflection
    /// или переменной окружения <c>AURA_DDA_HANG_PHASE</c> у dev-копии.
    /// Позволяет воспроизвести «нативный вызов не вернулся» без драйверного
    /// зависания и проверить определение фазы, пометку выхода и остановку.
    /// </summary>
    private static string? s_testHangPhase = Environment.GetEnvironmentVariable("AURA_DDA_HANG_PHASE");

    private static void HoldPhaseForTest(DdaCapturePhase phase)
    {
        string? wanted = Volatile.Read(ref s_testHangPhase);
        if (wanted is null ||
            !string.Equals(wanted, phase.ToString(), StringComparison.OrdinalIgnoreCase)) return;
        Log.Warn("Capture", $"Диагностический стенд: поток DDA остановлен в фазе {phase} " +
                            "(AURA_DDA_HANG_PHASE) — имитация невозврата нативного вызова");
        Thread.Sleep(Timeout.Infinite);
    }

    private static long QpcToTicks(long qpc) =>
        (long)(qpc * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private static TimeSpan LifecycleNow() => TimeSpan.FromSeconds(
        (double)System.Diagnostics.Stopwatch.GetTimestamp() /
        System.Diagnostics.Stopwatch.Frequency);

    /// <summary>
    /// Согласованный снимок потока захвата для сторожа. Никаких замков захвата и
    /// никаких вызовов D3D/DXGI: только атомарное чтение уже опубликованных полей.
    /// </summary>
    public bool TryGetDiagnostics(out CaptureDiagnosticsSnapshot snapshot)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            long sequence = Volatile.Read(ref _diagnosticsSequence);
            if (TryReadPublishedDiagnostics(sequence, out snapshot)) return snapshot.HasData;
            Thread.SpinWait(2);
        }

        snapshot = CaptureDiagnosticsSnapshot.Empty;
        return false;
    }

    // Нечётный номер означает запись, изменившийся — что поля взяты из разных
    // публикаций. Ни один из этих снимков нельзя использовать даже для имени выхода.
    internal bool TryReadPublishedDiagnostics(long sequence, out CaptureDiagnosticsSnapshot snapshot)
    {
        snapshot = CaptureDiagnosticsSnapshot.Empty;
        if ((sequence & 1) != 0) return false;

        var read = new CaptureDiagnosticsSnapshot(
            "DesktopDuplication",
            (DdaCapturePhase)Volatile.Read(ref _publishedPhase),
            Volatile.Read(ref _publishedPhaseSinceQpc),
            Volatile.Read(ref _publishedLastLoopProgressQpc),
            Volatile.Read(ref _publishedLoopSequence),
            Volatile.Read(ref _publishedFramesReceived),
            Volatile.Read(ref _publishedFramesAccepted),
            Volatile.Read(ref _publishedLastHResult),
            Volatile.Read(ref _publishedManagedThreadId),
            Volatile.Read(ref _publishedNativeThreadId),
            Volatile.Read(ref _publishedGeneration),
            Volatile.Read(ref _publishedMonitorDeviceId) ?? "",
            Volatile.Read(ref _publishedAtQpc));

        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _diagnosticsSequence) != sequence) return false;
        snapshot = read;
        return true;
    }

    /// <summary>Строка для лога; пустая, если поток ещё ничего не публиковал.</summary>
    internal string DescribeDiagnostics()
    {
        if (!TryGetDiagnostics(out CaptureDiagnosticsSnapshot snapshot)) return "снимок DDA недоступен";
        return snapshot.Describe(QpcNow(), System.Diagnostics.Stopwatch.Frequency);
    }

    /// <summary>
    /// Пометить выход занятым, потому что его дупликацию удерживает незавершившаяся
    /// сессия этого объекта. Пометка нужна всем будущим попыткам DDA в процессе.
    /// </summary>
    internal void MarkOutputHeld(string reason)
    {
        bool available = TryGetDiagnostics(out CaptureDiagnosticsSnapshot snapshot);
        string identity = available && !string.IsNullOrEmpty(snapshot.MonitorDeviceId)
            ? snapshot.MonitorDeviceId
            : _monitorIdentity ?? "";
        long generation = available ? snapshot.Generation : Interlocked.Read(ref _generation);
        HeldCaptureOutputs.TryHold(identity, generation, reason,
            available ? snapshot.Describe(QpcNow(), System.Diagnostics.Stopwatch.Frequency) : null);
    }

    private void SetPhase(DdaCapturePhase phase, int lastHResult = 0)
    {
        lock (_diagnosticsSync)
        {
            long now = QpcNow();
            if (phase != _diagPhase)
            {
                _diagPhase = phase;
                _diagPhaseSinceQpc = now;
            }
            if (lastHResult != 0) _diagLastHResult = lastHResult;
            PublishDiagnosticsLocked(now);
        }
        // Стенд замораживает поток уже ПОСЛЕ публикации фазы: сторож должен
        // увидеть именно ту фазу, в которой поток завис.
        HoldPhaseForTest(phase);
    }

    /// <summary>
    /// Цикл захвата вернулся из вызова. Считается прогрессом даже без кадра:
    /// на статичном экране AcquireNextFrame штатно отвечает WAIT_TIMEOUT, и это
    /// не зависание. Счётчика кадров для этого мало — он на статичном экране ноль.
    /// </summary>
    private void MarkLoopProgress(int lastHResult = 0)
    {
        lock (_diagnosticsSync)
        {
            long now = QpcNow();
            _diagLoopSequence++;
            _diagLastLoopProgressQpc = now;
            if (lastHResult != 0) _diagLastHResult = lastHResult;
            PublishDiagnosticsLocked(now);
        }
    }

    private void PublishDiagnosticsLocked(long now)
    {
        Interlocked.Increment(ref _diagnosticsSequence);   // нечётное — идёт запись
        Volatile.Write(ref _publishedPhase, (int)_diagPhase);
        Volatile.Write(ref _publishedPhaseSinceQpc, _diagPhaseSinceQpc);
        Volatile.Write(ref _publishedLoopSequence, _diagLoopSequence);
        Volatile.Write(ref _publishedLastLoopProgressQpc, _diagLastLoopProgressQpc);
        Volatile.Write(ref _publishedFramesReceived, Interlocked.Read(ref _framesReceived));
        Volatile.Write(ref _publishedFramesAccepted, Interlocked.Read(ref _framesAccepted));
        Volatile.Write(ref _publishedLastHResult, _diagLastHResult);
        Volatile.Write(ref _publishedManagedThreadId, _diagManagedThreadId);
        Volatile.Write(ref _publishedNativeThreadId, _diagNativeThreadId);
        Volatile.Write(ref _publishedGeneration, Interlocked.Read(ref _generation));
        Volatile.Write(ref _publishedMonitorDeviceId, _monitorIdentity);
        Volatile.Write(ref _publishedAtQpc, now);
        Interlocked.Increment(ref _diagnosticsSequence);   // чётное — снимок согласован
    }

    /// <summary>Начать публикацию с чистого листа (Prepare перед стартом потока).</summary>
    private void ResetDiagnostics(long generation)
    {
        lock (_diagnosticsSync)
        {
            long now = QpcNow();
            _diagPhase = DdaCapturePhase.None;
            _diagPhaseSinceQpc = now;
            _diagLoopSequence = 0;
            _diagLastLoopProgressQpc = 0;
            _diagLastHResult = 0;
            _diagManagedThreadId = 0;
            _diagNativeThreadId = 0;
            Interlocked.Exchange(ref _generation, generation);
            PublishDiagnosticsLocked(now);
        }
    }

    public void Prepare(int monitorIndex, int targetFps, bool captureCursor, long generation)
    {
        lock (_sync)
        {
            StopInternal();
            if (_threadStuck)
                throw new InvalidOperationException("Предыдущий поток DDA не остановился");

            _monitorIndex = monitorIndex;
            _monitorIdentity ??= MonitorLayout.IdentityFor(monitorIndex);
            // Вторую дупликацию того же выхода в этом процессе открыть нельзя.
            // Если выход удерживает незавершившаяся сессия — это отдельный,
            // понятный отказ ДО нативного DuplicateOutput, а не E_INVALIDARG,
            // который цикл восстановления принимал за обычный сбой и повторял.
            if (HeldCaptureOutputs.IsHeld(_monitorIdentity, out HeldCaptureOutput held))
                throw new CaptureOutputHeldException(held);

            _targetFps = targetFps;
            _generation = generation;
            ResetDiagnostics(generation);
            _captureCursor = captureCursor;
            _prepared = false;
            _minFrameIntervalTicks = targetFps > 0 ? 10_000_000L / targetFps : 0;
            _lastAcceptedTicks = 0;
            _lastImageTicks = 0;
            _slotGate = Encoding.CaptureGate.UsesSlotGate && targetFps > 0 ? new Encoding.CaptureSlotGate(targetFps, Encoding.CaptureGate.PerSlot) : null;
            _firstFrameSinceStart = true;
            _lifecycle.Reset();
            _cursorTracker.Reset();
            _lastDdaVisible = false;
            _resetCursorOnNextFrame = 1;
            _cursorValidationWarnings.Clear();
            Interlocked.Exchange(ref _framesReceived, 0);
            Interlocked.Exchange(ref _framesAccepted, 0);
            Interlocked.Exchange(ref _invalidCursorShapes, 0);

            CreateDeviceAndDuplication();
            _prepared = true;
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (!_prepared || _duplication is null)
                throw new InvalidOperationException("DDA не подготовлен");
            if (_run is not null)
                throw new InvalidOperationException("DDA уже запущен");

            // Признак работы СВОЙ у каждого потока, а не общее поле. Иначе брошенный
            // поток (не успевший выйти к моменту перезапуска) оживал бы вместе с новым:
            // два потока на одной дупликации — гарантированный крах.
            var token = new RunToken();
            _run = token;
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _threadFinished = finished.Task;
            _thread = new Thread(() =>
            {
                try { CaptureLoop(token); }
                finally { finished.TrySetResult(); }
            })
            {
                IsBackground = true,
                Name = "DesktopDuplication",
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();

            Log.Info("Capture", $"Захват запущен (Desktop Duplication): монитор #{_monitorIndex}, " +
                                $"{Width}x{Height}, target {_targetFps} fps");
        }
    }

    /// <summary>Создаёт устройство на адаптере нужного монитора и открывает дупликацию.</summary>
    private void CreateDeviceAndDuplication()
    {
        // Каждая попытка пересоздания — это продвижение потока: он активно
        // работает, даже если дупликация ещё не открылась. Сторож не должен
        // принимать штатное ожидание доступности (до 5 с) за зависание.
        MarkLoopProgress();

        // Проверка до любых нативных вызовов DXGI: выход, удерживаемый зависшей
        // сессией, нельзя даже пытаться открыть заново в этом процессе.
        if (HeldCaptureOutputs.IsHeld(_monitorIdentity, out HeldCaptureOutput heldOutput))
            throw new CaptureOutputHeldException(heldOutput);

        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; ; a++)
        {
            var nextAdapter = factory.EnumAdapters1(a, out IDXGIAdapter1 adapter);
            if (nextAdapter == Vortice.DXGI.ResultCode.NotFound) break;
            nextAdapter.CheckError();
            using (adapter)
            {
                for (uint o = 0; ; o++)
                {
                    var nextOutput = adapter.EnumOutputs(o, out IDXGIOutput output);
                    if (nextOutput == Vortice.DXGI.ResultCode.NotFound) break;
                    nextOutput.CheckError();
                    using (output)
                    {
                        var desc = output.Description;
                        if (!string.Equals(MonitorLayout.DeviceId(desc.DeviceName), _monitorIdentity,
                                StringComparison.OrdinalIgnoreCase)) continue;

                        long luid = adapter.Description.Luid;
                        EnsureCaptureDevice(adapter, luid);
                        var bounds = desc.DesktopCoordinates;
                        InstallDuplication(output, desc.DeviceName, luid,
                            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
                        return;
                    }
                }
            }
        }
        throw new InvalidOperationException("Выбранный монитор отключён");
    }

    private void EnsureCaptureDevice(IDXGIAdapter1 adapter, long luid)
    {
        if (_device is not null)
        {
            if (_deviceAdapterLuid == luid) return;
            // Живая сессия делит устройство с энкодером и брокером кадров.
            // Смена адаптера требует пересборки всего конвейера.
            if (_thread is { IsAlive: true })
                throw new InvalidOperationException(
                    $"Устройство захвата создано на другом адаптере (LUID 0x{_deviceAdapterLuid:X16}, " +
                    $"нужен 0x{luid:X16}) — выход {_monitorIdentity} недоступен на этом устройстве");
            Log.Warn("Capture", $"Устройство захвата пересоздаю под адаптер выхода: " +
                                $"LUID 0x{_deviceAdapterLuid:X16} → 0x{luid:X16}");
        }

        SetPhase(DdaCapturePhase.CreateDevice);
        var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, flags, levels,
            out ID3D11Device device, out _, out ID3D11DeviceContext context).CheckError();
        try
        {
            using var mt = device.QueryInterface<ID3D11Multithread>();
            mt.SetMultithreadProtected(true);
            GpuPriority.TryRaise(device);
            Aura.Core.Diagnostics.GpuResourceLedger.Track(device, "захват DDA");
        }
        catch
        {
            context.Dispose();
            device.Dispose();
            throw;
        }

        var old = (Rotator: _rotator, Context: _context, Device: _device);
        _rotator = null;
        _context = context;
        _device = device;
        _deviceAdapterLuid = luid;
        old.Rotator?.Dispose();
        old.Context?.Dispose();
        old.Device?.Dispose();
    }

    private IDXGIOutputDuplication DuplicateOutput(IDXGIOutput1 output, string outputName, long adapterLuid)
    {
        SetPhase(DdaCapturePhase.DuplicateOutput1);
        Exception duplicate1Error;
        try
        {
            using var output5 = output.QueryInterface<IDXGIOutput5>();
            return output5.DuplicateOutput1(_device!, [Format.B8G8R8A8_UNorm]);
        }
        catch (Exception ex) when (DdaDuplicationPolicy.ShouldFallBackToLegacy(DuplicationHResult(ex)))
        {
            duplicate1Error = ex;
            Log.Info("Capture", $"DuplicateOutput1 недоступен " +
                                $"(0x{DuplicationHResult(ex):X8}) — использую DuplicateOutput");
        }

        SetPhase(DdaCapturePhase.DuplicateOutput);
        try { return output.DuplicateOutput(_device!); }
        catch (Exception legacyError)
        {
            LogDuplicateOutputFailure(DuplicationHResult(duplicate1Error), duplicate1Error,
                DuplicationHResult(legacyError), legacyError, adapterLuid, outputName);
            throw;
        }
    }

    private void InstallDuplication(IDXGIOutput output, string outputName, long luid, int width, int height)
    {
        // До готовности поворота все новые COM-объекты принадлежат этой попытке.
        var nextOutput = output.QueryInterface<IDXGIOutput1>();
        IDXGIOutputDuplication? nextDuplication = null;
        DdaFrameRotator? nextRotator = null;
        try
        {
            nextDuplication = DuplicateOutput(nextOutput, outputName, luid);
            var description = nextDuplication.Description;
            var mode = description.ModeDescription;
            var rotation = description.Rotation;
            var (frameWidth, frameHeight) = DdaFrameRotator.OutputSize((int)mode.Width, (int)mode.Height, rotation);
            if (mode.Width > 0 && mode.Height > 0 && (frameWidth != width || frameHeight != height))
            {
                Log.Info("Capture", $"Выход сообщил {width}x{height}, дупликация отдаёт " +
                                    $"{mode.Width}x{mode.Height} — беру размер дупликации");
                (width, height) = (frameWidth, frameHeight);
            }
            if (rotation is ModeRotation.Rotate90 or ModeRotation.Rotate180 or ModeRotation.Rotate270)
                nextRotator = new DdaFrameRotator(_device!, _context!, (int)mode.Width, (int)mode.Height, rotation);
            Log.Info("Capture", $"DDA: {mode.Format}, поворот {rotation}, поверхность {mode.Width}x{mode.Height} → {width}x{height}");
        }
        catch
        {
            nextRotator?.Dispose();
            nextDuplication?.Dispose();
            nextOutput.Dispose();
            throw;
        }

        var previousRotator = _rotator;
        _output = nextOutput;
        _duplication = nextDuplication;
        _rotator = nextRotator;
        Width = width;
        Height = height;
        previousRotator?.Dispose();
    }

    /// <summary>
    /// У обоих DuplicateOutput отказали. Пишем всё, что позволяет отличить
    /// «выход удерживают» от «не то устройство/адаптер/фабрика»: без этого
    /// E_INVALIDARG в логе — приговор без причины.
    /// </summary>
    private void LogDuplicateOutputFailure(
        int duplicate1Code,
        Exception? duplicate1Error,
        int legacyCode,
        Exception legacyError,
        long adapterLuid,
        string outputName)
    {
        string hint = "";
        if (HeldCaptureOutputs.IsHeld(_monitorIdentity, out HeldCaptureOutput held))
        {
            hint = $"; выход помечен как удерживаемый: {held.Describe()}";
        }
        else if (legacyCode == unchecked((int)0x80070057))
        {
            hint = "; E_INVALIDARG без известного владельца: проверяю LUID устройства/адаптера и " +
                   "свежесть фабрики — это может быть неверное устройство, а не занятый выход";
        }

        Log.Error("Capture",
            $"DuplicateOutput не создан: DuplicateOutput1 0x{unchecked((uint)duplicate1Code):X8}" +
            (duplicate1Error is null ? "" : $" ({duplicate1Error.Message})") +
            $", DuplicateOutput 0x{unchecked((uint)legacyCode):X8} ({legacyError.Message}); " +
            $"устройство LUID 0x{_deviceAdapterLuid ?? 0:X16}, адаптер выхода 0x{adapterLuid:X16} " +
            $"(совпадает: {_deviceAdapterLuid == adapterLuid}), выход {outputName}, " +
            $"identity {_monitorIdentity}, фабрика создана заново в этом вызове; " +
            $"фильтр fallback: {DdaDuplicationPolicy.ShouldFallBackToLegacy(legacyCode)}{hint}");
    }

    /// <summary>Сколько ждать «затравочный» кадр сразу после создания дупликации.
    ///
    /// Короткий намеренно: если системе нечего отдать, ждать нечего — настоящий
    /// первый кадр заберёт обычный цикл.
    /// </summary>
    private const int PrimeTimeoutMs = 16;

    /// <summary>
    /// Выбросить первый кадр дупликации, если он не несёт ни одного обновления экрана.
    ///
    /// ЗАЧЕМ. Сразу после DuplicateOutput система отдаёт поверхность, в которую ещё
    /// не скопировала ни одного обновления рабочего стола: AcquireNextFrame отвечает
    /// успехом, а AccumulatedFrames равен нулю. Содержимое такой поверхности — это
    /// рабочий стол на момент, который нам неизвестен, и он может быть заметно старше
    /// текущего. Для записи это незаметно (следующий кадр всё перекроет), а для
    /// скриншота это ровно тот симптом, с которым пришёл отчёт: человек снимает
    /// область поверх своего окна, а на снимке оказывается окно, лежащее ПОД ним.
    /// Собственный образец Microsoft (DesktopDuplication) так же пропускает первый
    /// кадр и начинает со второго.
    ///
    /// ПОЧЕМУ ЭТО ВАЖНО НЕ ТОЛЬКО ПРИ СТАРТЕ. Дупликация пересоздаётся на каждой
    /// смене режима экрана, а она происходит ровно тогда, когда человек выходит из
    /// игры в своё окно. После пересоздания <c>_firstFrameSinceStart</c> публикует
    /// первый же кадр без условий — то есть ту самую неинициализированную
    /// поверхность, и она уезжает в буфер как «текущий экран».
    ///
    /// Забранный кадр приходится отпускать в любом случае: вернуть его системе
    /// непрочитанным нельзя. Для записи потеря одного кадра ничего не стоит —
    /// пейсер закрывает дыру дубликатом, — а ждём мы не дольше PrimeTimeoutMs.
    /// </summary>
    private void DiscardStaleFirstFrame(IDXGIOutputDuplication duplication)
    {
        SetPhase(DdaCapturePhase.Prime);
        IDXGIResource? resource = null;
        bool acquired = false;
        try
        {
            SharpGen.Runtime.Result result =
                duplication.AcquireNextFrame(PrimeTimeoutMs, out var info, out resource);
            if (result == Vortice.DXGI.ResultCode.WaitTimeout) return;
            result.CheckError();
            acquired = true;

            // После Alt-Tab форма указателя может прийти только с этой поверхностью.
            // Сохраняем её до публикации следующего кадра, пока ещё держим дупликацию.
            _cursorTracker.Track(ReadCursorUpdate(duplication, info));
            if (info.AccumulatedFrames == 0)
                Log.Info("Capture", "DDA: первый кадр дупликации без обновлений — пропущен как устаревший");
        }
        catch (Exception ex) when (!DeviceLoss.IsDeviceLost(ex))
        {
            Log.Info("Capture", $"DDA: затравочный кадр не взят ({ex.Message})");
        }
        finally
        {
            resource?.Dispose();
            // Отпускаем только то, что взяли: ReleaseFrame без кадра — это
            // DXGI_ERROR_INVALID_CALL, а на нём цикл захвата пересоздаёт сессию.
            if (acquired)
                try { duplication.ReleaseFrame().CheckError(); }
                catch (Exception ex) when (!DeviceLoss.IsDeviceLost(ex))
                {
                    Log.Warn("Capture", $"DDA не освободил начальный кадр: {ex.Message}");
                }
        }
    }

    /// <summary>Признак «этому потоку ещё работать». Свой на каждый запуск захвата.</summary>
    private sealed class RunToken { public volatile bool Running = true; }
    private RunToken? _run;

    private void CaptureLoop(RunToken token)
    {
        try
        {
            using var timer = new Interop.PreciseTimer();
            using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.Capture, "DDA");
            InitializeLoopDiagnostics();
            while (token.Running)
            {
                try { CaptureNextFrame(token, timer); }
                // WAIT_TIMEOUT на статичном рабочем столе тоже означает,
                // что поток вернулся из драйвера и продолжает работу.
                finally { MarkLoopProgress(); }
            }
        }
        catch (Exception ex)
        {
            if (!token.Running) return;
            token.Running = false;
            var (kind, message) = ex switch
            {
                CaptureFrameSizeMismatchException =>
                    (CaptureFailureKind.CaptureFormatChanged, "DDA: изменился размер поверхности поворота"),
                _ when DeviceLoss.IsDeviceLost(ex) =>
                    (CaptureFailureKind.DeviceLost, "DDA: потеряно GPU-устройство"),
                _ => (CaptureFailureKind.BackendUnavailable, "DDA: ошибка получения кадра")
            };
            Log.Error("Capture", $"{message}: {ex}");
            NotifyFailure(new CaptureFailure(kind, ex, message, _generation));
        }
    }

    private void NotifyFailure(CaptureFailure failure)
    {
        try { Failed?.Invoke(failure); }
        catch (Exception ex) { Log.Error("Capture", $"Ошибка обработчика отказа DDA: {ex}"); }
    }

    private void InitializeLoopDiagnostics()
    {
        lock (_diagnosticsSync)
        {
            // Идентичность потока и стартовый отсчёт прогресса: сторожу нужно
            // отличать «цикл ещё не начался» от «цикл встал».
            long now = QpcNow();
            _diagManagedThreadId = Environment.CurrentManagedThreadId;
            _diagNativeThreadId = NativeMethods.GetCurrentThreadId();
            _diagPhase = DdaCapturePhase.Idle;
            _diagPhaseSinceQpc = now;
            _diagLoopSequence = 0;
            _diagLastLoopProgressQpc = now;
            _diagLastHResult = 0;
            PublishDiagnosticsLocked(now);
        }
    }

    private void CaptureNextFrame(RunToken token, Interop.PreciseTimer timer)
    {
        if (_duplication is not { } duplication)
        {
            RecreateDuplication(token);
            return;
        }

        // DXGI накапливает обновления. Ждём допустимый слот до обращения к
        // драйверу, чтобы не занимать общий D3D-контекст ожиданием кадра.
        WaitForCaptureInterval(timer);
        if (!token.Running) return;
        SetPhase(DdaCapturePhase.Acquire);
        IDXGIResource? resource = null;
        bool acquired = false, processed = false;
        try
        {
            var result = duplication.AcquireNextFrame(0, out var info, out resource);
            if (!AcceptAcquireResult(result, token, timer)) return;
            acquired = true;
            if (resource is not null && token.Running) PublishDesktopFrame(duplication, resource, info);
            processed = true;
        }
        finally
        {
            // Отдельные обязательства DXGI. Ссылку на ресурс и блокировку
            // дупликации нужно вернуть даже при исключении в FrameArrived.
            try { resource?.Dispose(); }
            finally { if (acquired) ReleaseFrameOrRecover(token, duplication, processed); }
        }
    }

    private void WaitForCaptureInterval(Interop.PreciseTimer timer)
    {
        if (!Encoding.CaptureGate.WantsUnlimitedDelivery && _minFrameIntervalTicks > 0 && _lastAcceptedTicks > 0)
        {
            // Тот же предел, что в отборе ниже: ближе к прошлому кадр всё
            // равно лишний (см. EncoderCfrPolicy.CaptureMinIntervalTicks)
            long waitTicks = _lastAcceptedTicks +
                             Encoding.EncoderCfrPolicy.CaptureMinIntervalTicks(_targetFps) - 10_000 -
                             QpcToTicks(System.Diagnostics.Stopwatch.GetTimestamp());
            if (waitTicks > 5_000)
            {
                // Idle-сон ограничения FPS — не зависание: сторож смотрит
                // на продвижение цикла, а не на наличие кадров.
                SetPhase(DdaCapturePhase.Idle);
                timer.Wait(waitTicks);
            }
        }
    }

    private bool AcceptAcquireResult(SharpGen.Runtime.Result result, RunToken token, Interop.PreciseTimer timer)
    {
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
        {
            // Статичный экран — норма, ровный CFR добивает пейсер дубликатами
            SetPhase(DdaCapturePhase.Idle, result.Code);
            timer.Wait(20_000); // 2 мс
            return false;
        }
        if (DdaDuplicationPolicy.ShouldRecreateFrameSession(result.Code))
        {
            SetPhase(DdaCapturePhase.Acquire, result.Code);
            // ACCESS_LOST — штатная смена fullscreen/desktop mode.
            // INVALID_CALL означает, что предыдущий ReleaseFrame сорвался;
            // повтор на той же duplication-сессии будет вечным циклом ошибок.
            string cause = result == Vortice.DXGI.ResultCode.InvalidCall
                ? "нарушен жизненный цикл кадра"
                : "смена режима";
            DdaLifecycleState lifecycle = _lifecycle.RecordInvalidation(LifecycleNow());
            if (lifecycle == DdaLifecycleState.Storm) HoldTransitionStorm(token, cause);
            if (_lifecycle.InvalidationsInWindow == 1)
                Log.Warn("Capture", $"Дупликация повреждена ({cause}, {DeviceHealth()}) — пересоздаю");
            RecreateDuplication(token);
            return false;
        }
        result.CheckError();
        return true;
    }

    private void PublishDesktopFrame(IDXGIOutputDuplication dup, IDXGIResource resource, in OutduplFrameInfo frameInfo)
    {
        // Кадры после пересоздания идут в запись сразу. Раньше после каждой
        // потери дупликации они две секунды выбрасывались «до стабилизации»:
        // у друга в TF2 и L4D2 это давало стоп-кадры ровно по 2 с на каждом
        // Alt+Tab и оверлее. Устаревший первый кадр и так отсекает
        // DiscardStaleFirstFrame, а окно в 2 с нужно только для счёта шторма.
        if (!DdaLifecycleMonitor.PublishesFrames(_lifecycle.ObserveUsefulFrame(LifecycleNow())))
            return;
        // AccumulatedFrames == 0 — обновился только курсор, картинка та же.
        // Но ПЕРВЫЙ кадр после старта отдаём всегда: на статичном экране
        // (типичная ситуация при скриншоте) система иначе не присылает ни
        // одного кадра, и одноразовый захват отваливался по таймауту.
        // Позицию и форму курсора забираем ДО отбора кадров: система присылает
        // их и в кадрах, где картинка не менялась, а второй раз их не повторит.
        // Всё, что не уедет с этим кадром, трекер оставит до следующего.
        SetPhase(DdaCapturePhase.Cursor);
        CaptureCursorUpdate cursorUpdate = ReadCursorUpdate(dup, frameInfo);
        bool cursorChanged = _cursorTracker.Track(cursorUpdate);
        if (!DesktopFramePolicy.ShouldCapture(
                frameInfo.AccumulatedFrames, _firstFrameSinceStart, cursorChanged))
            return;
        _firstFrameSinceStart = false;

        Interlocked.Increment(ref _framesReceived);

        long ticks = frameInfo.LastPresentTime > 0
            ? QpcToTicks(frameInfo.LastPresentTime)
            : QpcToTicks(System.Diagnostics.Stopwatch.GetTimestamp());

        // Кадры «только курсор» и настоящие кадры считаются РАЗДЕЛЬНО: иначе
        // событие мыши, принятое за пару миллисекунд до кадра игры, отменяло
        // сам кадр — и в запись уходил повтор вместо нового изображения.
        bool hasNewImage = frameInfo.AccumulatedFrames > 0;
        long gateTicks = hasNewImage ? _lastImageTicks : _lastAcceptedTicks;
        bool admitted = _slotGate is { } slotGate
            ? slotGate.AdmitDesktopUpdate(ticks, hasNewImage)
            : !Encoding.EncoderCfrPolicy.CaptureTooSoon(ticks, gateTicks, _targetFps);
        if (!admitted) return;

        if (hasNewImage) _lastImageTicks = ticks;
        _lastAcceptedTicks = ticks;

        Interlocked.Increment(ref _framesAccepted);

        using var texture = resource.QueryInterface<ID3D11Texture2D>();
        ID3D11Texture2D surface;
        if (_rotator is { } rotator)
        {
            // Поворот на GPU — отдельная стадия: зависание внутри неё
            // должно быть видно сторожу отдельно от Acquire и обработчика.
            SetPhase(DdaCapturePhase.Rotate);
            surface = rotator.Rotate(texture);
        }
        else
        {
            surface = texture;
        }

        SetPhase(DdaCapturePhase.FrameArrived);
        FrameArrived?.Invoke(new CapturedSurface(
            surface,
            ticks,
            _generation,
            _cursorTracker.Capture,
            CaptureSurfaceScope.Monitor,
            TargetRevision: 0));
        _cursorTracker.Delivered();
    }

    private void ReleaseFrameOrRecover(RunToken token, IDXGIOutputDuplication duplication, bool processed)
    {
        try
        {
            SetPhase(DdaCapturePhase.ReleaseFrame);
            duplication.ReleaseFrame().CheckError();
            SetPhase(DdaCapturePhase.Idle);
        }
        catch (Exception ex)
        {
            SetPhase(DdaCapturePhase.ReleaseFrame, DuplicationHResult(ex));
            if (!token.Running) return;
            if (!processed)
            {
                Log.Warn("Capture", $"DDA не освободил кадр после ошибки его обработки: {ex.Message}");
                return; // Пересборкой займётся обработчик исходной ошибки.
            }
            if (DeviceLoss.IsDeviceLost(ex)) throw;

            // После неуспешного ReleaseFrame следующий AcquireNextFrame возвращает
            // INVALID_CALL. Эталонный DDA sample Microsoft завершает текущую сессию;
            // здесь делаем то же, но сразу пересоздаём её без заморозки replay.
            DdaLifecycleState lifecycle = _lifecycle.RecordInvalidation(LifecycleNow());
            if (lifecycle == DdaLifecycleState.Storm)
            {
                HoldTransitionStorm(token, "ошибка ReleaseFrame");
            }
            if (_lifecycle.InvalidationsInWindow == 1)
                Log.Warn("Capture", $"DDA ReleaseFrame завершился ошибкой — пересоздаю дупликацию: {ex.Message}");
            RecreateDuplication(token);
        }
    }

    private void HoldTransitionStorm(RunToken token, string cause)
    {
        Log.Warn("Capture", $"DDA: серия смен режима ({cause}) — жду стабилизации рабочего стола");
        for (int i = 0; i < 30 && token.Running; i++)
        {
            // Ожидание стабилизации — штатная пауза того же потока, а не
            // зависание: помечаем как Idle и продвигаем прогресс, иначе сторож
            // принял бы трёхсекундную паузу за мёртвый поток.
            SetPhase(DdaCapturePhase.Idle);
            Thread.Sleep(100);
            MarkLoopProgress();
        }
        _lifecycle.Reset();
    }

    private CaptureCursorUpdate ReadCursorUpdate(
        IDXGIOutputDuplication duplication,
        in OutduplFrameInfo info)
    {
        bool resetState = Interlocked.Exchange(ref _resetCursorOnNextFrame, 0) != 0;
        if (!_captureCursor)
            return new CaptureCursorUpdate(
                CaptureCursorMode.Separate, false, false, 0, 0, null, resetState);

        bool ddaHasPosition = info.LastMouseUpdateTime != 0;
        if (ddaHasPosition) _lastDdaVisible = info.PointerPosition.Visible;
        var (hasPosition, visible, hasVisibility) = DdaCursorVisibility.Resolve(
            ddaHasPosition,
            info.PointerPosition.Visible,
            SystemCursorShowing(),
            _lastDdaVisible);
        int x = ddaHasPosition ? info.PointerPosition.Position.X : 0;
        int y = ddaHasPosition ? info.PointerPosition.Position.Y : 0;
        DdaCursorShape? cursorShape = null;

        if (info.PointerShapeBufferSize > 0)
        {
            try
            {
                int bufferSize = checked((int)info.PointerShapeBufferSize);
                if (bufferSize > 16 * 1024 * 1024)
                {
                    WarnInvalidCursorShape($"Буфер формы курсора слишком велик: {bufferSize} байт.");
                }
                else
                {
                    byte[] buffer = new byte[bufferSize];
                    unsafe
                    {
                        fixed (byte* pointer = buffer)
                        {
                            duplication.GetFramePointerShape(
                                (uint)buffer.Length,
                                (nint)pointer,
                                out uint required,
                                out OutduplPointerShapeInfo shapeInfo).CheckError();

                            int payloadLength = checked((int)Math.Min(required, (uint)buffer.Length));
                            if (!DdaCursorShape.TryCreate(
                                    (int)shapeInfo.Type,
                                    checked((int)shapeInfo.Width),
                                    checked((int)shapeInfo.Height),
                                    checked((int)shapeInfo.Pitch),
                                    buffer.AsSpan(0, payloadLength),
                                    out cursorShape,
                                    out string reason))
                            {
                                WarnInvalidCursorShape(reason);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                WarnInvalidCursorShape($"Форма курсора не прочитана: {ex.Message}");
            }
        }

        return new CaptureCursorUpdate(
            CaptureCursorMode.Separate,
            hasPosition,
            visible,
            x,
            y,
            cursorShape,
            resetState,
            hasVisibility);
    }

    /// <summary>
    /// Показывает ли система курсор прямо сейчас. null — спросить не удалось.
    /// Вызов дешёвый, его и так делают на каждый кадр: см. DdaCursorVisibility.
    /// </summary>
    private static bool? SystemCursorShowing()
    {
        try
        {
            var cursorInfo = new NativeMethods.CURSORINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.CURSORINFO>()
            };
            if (!NativeMethods.GetCursorInfo(ref cursorInfo)) return null;
            return (cursorInfo.flags & NativeMethods.CURSOR_SHOWING) != 0;
        }
        catch
        {
            return null;
        }
    }

    private void WarnInvalidCursorShape(string reason)
    {
        Interlocked.Increment(ref _invalidCursorShapes);
        if (_cursorValidationWarnings.Add(reason))
            Log.Warn("Capture", $"DDA: форма курсора пропущена: {reason}");
    }

    /// <summary>
    /// Жив ли ещё GPU-девайс на момент потери дупликации.
    ///
    /// ЗАЧЕМ. DXGI_ERROR_ACCESS_LOST в логе выглядит одинаково в двух совершенно разных
    /// случаях: обычное переключение полноэкранного режима (игра свернулась, сменилось
    /// разрешение) и сброс драйвера видеокарты, от которого у пользователя вылетают
    /// программы. Различает их только GetDeviceRemovedReason: при смене режима девайс
    /// цел и вернёт S_OK, при сбросе драйвера — DXGI_ERROR_DEVICE_REMOVED/RESET/HUNG.
    /// Без этой строки в логе остаётся гадание, виноват ли рекордер или драйвер.
    /// </summary>
    private string DeviceHealth()
    {
        try
        {
            if (_device is null) return "устройство не создано";
            SharpGen.Runtime.Result reason = _device.DeviceRemovedReason;
            return reason.Success
                ? "устройство цело"
                : $"устройство потеряно: 0x{unchecked((uint)reason.Code):X8}";
        }
        catch (Exception ex)
        {
            return $"состояние устройства неизвестно: {ex.Message}";
        }
    }

    private void RecreateDuplication(RunToken token)
    {
        int temporaryFailures = 0;
        int previousWidth = Width;
        int previousHeight = Height;
        var result = DuplicationRecovery.Run(
            isRunning: () => token.Running,
            resetCurrent: () =>
            {
                _duplication?.Dispose(); _duplication = null;
                _output?.Dispose(); _output = null;
            },
            create: CreateDeviceAndDuplication,
            delay: Thread.Sleep,
            isTemporary: ex => DuplicationRecovery.IsTemporaryHResult(DuplicationHResult(ex)),
            maxTemporaryMilliseconds: 5_000,
            elapsedMilliseconds: () => Environment.TickCount64,
            temporaryFailure: ex =>
            {
                if (++temporaryFailures == 1 || temporaryFailures % 20 == 0)
                    Log.Warn("Capture", $"Жду доступ к дупликации: {ex.Message}");
            },
            // Secure desktop belongs to Windows; rebuilding the encoder cannot grant access.
            waitUntilAvailable: ex => DuplicationHResult(ex) == unchecked((int)0x80070005));

        if (result.Status == DuplicationRecoveryStatus.Restored)
        {
            if (Width != previousWidth || Height != previousHeight)
            {
                token.Running = false;
                var formatError = new InvalidOperationException(
                    $"Размер экрана изменился: {previousWidth}x{previousHeight} → {Width}x{Height}");
                Log.Warn("Capture", $"DDA: {formatError.Message} — пересобираю видеоконвейер");
                NotifyFailure(new CaptureFailure(
                    CaptureFailureKind.CaptureFormatChanged, formatError,
                    "DDA: сменился режим монитора", _generation));
                return;
            }
            _lastDdaVisible = false;
            Volatile.Write(ref _resetCursorOnNextFrame, 1);
            _firstFrameSinceStart = true;
            // Только здесь, а не при первом создании: одноразовый скриншот при
            // выключенном буфере создаёт дупликацию заново и на статичном экране живёт
            // ровно одним первым кадром. Выброси мы его — снимок ждал бы движения
            // мыши и падал по таймауту. А вот после смены режима экрана первый кадр
            // и есть та самая устаревшая поверхность (см. DiscardStaleFirstFrame).
            if (_duplication is { } restored) DiscardStaleFirstFrame(restored);
            Log.Info("Capture", "Дупликация восстановлена");
            return;
        }

        if (result.Status is DuplicationRecoveryStatus.Failed or DuplicationRecoveryStatus.TimedOut &&
            result.Error is { } error)
        {
            token.Running = false;
            Log.Warn("Capture", $"Дупликацию нельзя восстановить на текущем GPU-устройстве: {error.Message}");
            var kind = DeviceLoss.IsDeviceLost(error)
                ? CaptureFailureKind.DeviceLost
                : CaptureFailureKind.BackendUnavailable;
            NotifyFailure(new CaptureFailure(kind, error,
                result.Status == DuplicationRecoveryStatus.TimedOut
                    ? "DDA: доступ не вернулся за 5 секунд"
                    : "DDA: дупликация недоступна",
                _generation));
        }
    }

    internal static bool IsTemporaryDuplicationFailure(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            int code = current is SharpGen.Runtime.SharpGenException sharpGen
                ? sharpGen.ResultCode.Code
                : current.HResult;
            if (DuplicationRecovery.IsDesktopTransitionHResult(code))
                return true;
        }

        return false;
    }

    private static int DuplicationHResult(Exception ex) =>
        ex is SharpGen.Runtime.SharpGenException sharpGen
            ? sharpGen.ResultCode.Code
            : ex.HResult;

    public void Stop()
    {
        lock (_sync) StopInternal();
    }

    private void StopInternal()
    {
        if (!StopCompleted) return;
        _threadStuck = false;
        SetPhase(DdaCapturePhase.Stopping);
        _prepared = false;
        if (_run is not null) _run.Running = false;
        _run = null;

        var thread = _thread;
        _thread = null;

        // Ждём дольше прежних 1.5 секунды: пересоздание дупликации само по себе
        // занимает 200 мс сна плюс перебор адаптеров и создание устройства, и под
        // нагрузкой это укладывалось не всегда.
        if (thread is not null && (thread.ThreadState & System.Threading.ThreadState.Unstarted) == 0 &&
            !thread.Join(5000))
        {
            // Поток не вышел. Освобождать дупликацию и выход НЕЛЬЗЯ: он прямо сейчас
            // ими пользуется, а обращение к освобождённому COM-объекту роняет процесс
            // мгновенно и без единой строки в логе — ровно так приложение и падало
            // после «Дупликация потеряна». Держим ссылки в брошенном конвейере:
            // финализатор этих объектов тоже может зависнуть внутри драйвера.
            _threadStuck = true;   // Dispose не должен трогать устройство и контекст
            string reason = "поток захвата DDA не завершился за 5 секунд при остановке";
            MarkOutputHeld(reason);

            // Снимок и пометку выхода делаем ДО того, как движок уйдёт дальше и
            // бросит объекты. Дамп запросит движок на границе остановки (там у него
            // есть ещё ОС, сборка, адаптер и путь кодирования); самому источнику
            // второй дамп не нужен — ограничение частоты одно на процесс.
            string diagnostics = DescribeDiagnostics();
            Log.Warn("Capture", $"{reason} — объекты дупликации сохранены до завершения потока; {diagnostics}");
            return;
        }

        _duplication?.Dispose(); _duplication = null;
        _output?.Dispose(); _output = null;
        if (_threadFinished?.IsCompletedSuccessfully == true)
            HeldCaptureOutputs.ReleaseAfterStop(_monitorIdentity, _generation);
        _threadFinished = null;
    }

    /// <summary>Поток захвата не вышел — им ещё пользуются устройство и контекст.</summary>
    private volatile bool _threadStuck;
    private Task? _threadFinished;
    public Task? PendingStop => _threadStuck ? _threadFinished : null;
    public bool StopCompleted => !_threadStuck || _threadFinished?.IsCompletedSuccessfully == true;

    public void Dispose()
    {
        Stop();

        // Если поток застрял, он продолжает звать AcquireNextFrame и обработчик кадра
        // ровно на этих объектах. StopInternal их уже пощадил — здесь тоже нельзя,
        // иначе получается ровно тот краш, от которого защищались строчкой выше.
        if (_threadStuck)
        {
            Log.Warn("Capture", "Устройство DDA сохранено до выхода: поток захвата всё ещё жив; " +
                                DescribeDiagnostics());
            return;
        }

        _rotator?.Dispose(); _rotator = null;
        _context?.Dispose(); _context = null;
        _device?.Dispose(); _device = null;
        _deviceAdapterLuid = null;
    }
}
