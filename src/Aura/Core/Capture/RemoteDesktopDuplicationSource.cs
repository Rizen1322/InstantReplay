using System.Diagnostics;
using Aura.Core.Logging;
using Aura.Core.Capture.Host;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Aura.Core.Capture;

internal interface ICaptureSlotFence
{
    void WaitChildFence(long published);
    void ReleaseSlot(int slot);
}

/// <summary>
/// Захват монитора через дочерний процесс <c>Aura.exe --capture-host</c>.
///
/// ЗАЧЕМ. Зависший внутри драйвера нативный вызов DDA в процессе Aura нельзя ни
/// прервать, ни безопасно освободить: поток держит дупликацию до конца процесса.
/// Воркер изолирует этот отказ. Экран Aura видит через собственное processing-
/// устройство, а кадры получает по кольцу из трёх собственных разделяемых
/// BGRA-текстур.
///
/// СИНХРОНИЗАЦИЯ — ID3D11Fence, без IDXGIKeyedMutex:
/// • воркер скопировал кадр в слот → Signal(childFence, v), потом будит Aura;
/// • Aura перед чтением слота ставит Wait(childFence, v) в свою очередь GPU,
///   копирует слот в брокер и после этого Signal(parentFence, r);
/// • воркер перед повторным использованием слота ставит Wait(parentFence, r).
/// Текстуры, NT-хендлы и fence создаются один раз при инициализации сессии.
/// </summary>
internal sealed class RemoteDesktopDuplicationSource : IScreenCapture
{
    private readonly string? _requestedMonitorIdentity;
    private CaptureHostSession? _session;
    private Thread? _frameThread;
    private volatile bool _running;
    private volatile bool _failed;
    private volatile bool _stuck;
    private TaskCompletionSource? _frameLoopExit;
    private long _generation;
    private long _framesReceived;
    private long _framesAccepted;
    private EventWaitHandle? _stopEvent;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;

    public RemoteDesktopDuplicationSource(string? monitorIdentity) => _requestedMonitorIdentity = monitorIdentity;

    public ID3D11Device D3DDevice => _device ?? throw new InvalidOperationException("Захват не запущен");
    public ID3D11DeviceContext D3DContext => _context ?? throw new InvalidOperationException("Захват не запущен");
    public int Width { get; private set; }
    public int Height { get; private set; }
    public long FramesReceived => Interlocked.Read(ref _framesReceived);
    public long FramesAccepted => Interlocked.Read(ref _framesAccepted);
    public long InvalidCursorShapes => 0;
    internal int? HostProcessId => _session?.ChildProcessId;
    public Task? PendingStop { get; private set; }
    public bool StopCompleted => (!_stuck || PendingStop?.IsCompletedSuccessfully == true) &&
                                 (_session is null || _session.ChildExited);
    public event Action<CapturedSurface>? FrameArrived;
    public event Action<CaptureFailure>? Failed;

    public void Prepare(int monitorIndex, int targetFps, bool captureCursor, long generation)
    {
        if (_session is not null)
        {
            Stop();
            if (!_stuck)
            {
                _session.Dispose();
                _session = null;
                _device = null;
                _context = null;
            }
            else throw new RemoteCaptureHostUnavailableException("прежний сеанс захвата не остановлен");
        }
        RemoteCaptureFailureBudget.ThrowIfUnavailable();
        if (targetFps <= 0) targetFps = 60;
        string identity = _requestedMonitorIdentity ?? MonitorLayout.IdentityFor(monitorIndex);
        _generation = generation;
        _failed = false;
        try
        {
            _session = CaptureHostSession.Start(identity, targetFps, captureCursor, generation);
        }
        catch (Exception ex)
        {
            // Лишь переданный через RequireReady код относится к DDA. Например,
            // отказ доступа при создании IPC не связан со сменой рабочего стола.
            RemoteCaptureFailureBudget.NoteFailure(hresult:
                ex is System.Runtime.InteropServices.COMException ? ex.HResult : 0);
            Log.Error("Capture", $"Изолированный захват не поднялся ({ex.Message}); " +
                                 $"неудач подряд {RemoteCaptureFailureBudget.ConsecutiveFailures}");
            RemoteCaptureFailureBudget.ThrowIfUnavailable();
            throw;
        }
        _device = _session.Device;
        _context = _session.Context;
        Width = _session.Width;
        Height = _session.Height;
        Log.Info("Capture", $"Изолированный DDA готов: {Width}x{Height}, монитор {identity}, " +
                            $"PID воркера {_session.ChildProcessId}, адаптер LUID 0x{_session.AdapterLuid:X16}");
    }

    public void Start()
    {
        if (_session is null) throw new InvalidOperationException("Изолированный DDA не подготовлен");
        if (_running) throw new InvalidOperationException("Изолированный DDA уже запущен");
        _stopEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        _frameLoopExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = true;
        _frameThread = new Thread(FrameLoop)
        {
            IsBackground = true,
            Name = "AuraRemoteDda",
            Priority = ThreadPriority.AboveNormal
        };
        _frameThread.Start();
    }

    private void FrameLoop()
    {
        try { FrameLoopCore(); }
        catch (Exception ex)
        {
            if (_running) ReportFrameError(ex);
        }
        finally { _frameLoopExit?.TrySetResult(); }
    }

    private void FrameLoopCore()
    {
        var stop = _stopEvent; // Владелец события закрывает его в Stop после Join.
        if (stop is null) return;
        var watchdog = new DdaProgressWatchdog(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2.5),
            requiredConfirmations: 2, qpcFrequency: Stopwatch.Frequency);
        var waits = new WaitHandle[] { _session!.FrameEvent, stop };
        bool progressLogged = false;
        while (_running && _session is not null)
        {
            if (_session.ChildExited || _session.Failed)
            {
                HandleHostGone();
                return;
            }
            int index = WaitHandle.WaitAny(waits, 100);
            if (!_running) return;
            if (index == 1) return;
            if (index == 0)
            {
                while (_running && TryProcessNextFrame()) { }
            }

            long now = Stopwatch.GetTimestamp();
            CaptureDiagnosticsSnapshot? relayed = _session.ReadRelayedDiagnostics(now);
            if (relayed is { } snapshot)
            {
                long lastProgress = snapshot.LastLoopProgressQpc;
                double stalled = (now - lastProgress) / (double)Stopwatch.Frequency;
                var verdict = watchdog.Observe(new DdaProgressSample(
                    snapshot.LoopSequence, snapshot.LastLoopProgressQpc,
                    snapshot.PublishedQpc, snapshot.Phase, snapshot.Generation), now);
                if (verdict is DdaProgressVerdict.Suspect && !progressLogged)
                {
                    progressLogged = true;
                    Log.Warn("Capture", $"Воркер DDA не продвигается {stalled:F1} с — проверю ещё раз перед перезапуском");
                }
                else if (verdict == DdaProgressVerdict.Progressing)
                {
                    progressLogged = false;
                }
                else if (verdict == DdaProgressVerdict.Confirmed)
                {
                    Fail(CaptureFailureKind.BackendStalled,
                        $"поток Desktop Duplication в воркере не продвигается " +
                        $"({snapshot.Describe(now, Stopwatch.Frequency)})");
                    return;
                }
            }
            else if (_session.HeartbeatAgeSeconds() > 5)
            {
                Fail(CaptureFailureKind.BackendUnavailable, "воркер захвата перестал отвечать");
                return;
            }
        }
    }

    private unsafe bool TryProcessNextFrame()
    {
        if (_session is null) return false;
        int slot = -1;
        long best = long.MaxValue;
        for (int i = 0; i < CaptureHostProtocol.SlotCount; i++)
        {
            long sequence = _session.ReadSlotSequence(i);
            if (sequence > _session.LastProcessedSequence(i) && sequence < best)
            {
                best = sequence;
                slot = i;
            }
        }
        if (slot < 0) return false;

        long published = _session.ReadSlotPublishedFence(slot);
        long timestamp = _session.ReadSlotTimestamp(slot);
        CaptureCursorWire wire = _session.ReadCursorWire(slot);
        DdaCursorShape? shape = _session.ReadCursorShape(slot, wire);
        if (published <= 0) return false;

        // GPU-очередь Aura ждёт, пока воркер закончит копию в слот, и только затем
        // копирует его брокером/энкодером. Порядок команд — в одной очереди.
        var surface = new CapturedSurface(
            _session.SlotTexture(slot),
            timestamp,
            _generation,
            wire.ToUpdate(shape),
            CaptureSurfaceScope.Monitor,
            TargetRevision: 0);
        bool delivered = DeliverSlot(_session, slot, published, surface);
        if (!_failed) _session.MarkProcessed(slot, best);
        return delivered;
    }

    // Владеем слотом только после успешного Wait. При отвалившемся
    // устройстве не подтверждаем освобождение и не переиспользуем слот.
    internal bool DeliverSlot(ICaptureSlotFence fence, int slot, long published, CapturedSurface surface)
    {
        if (_failed) return false;
        try { fence.WaitChildFence(published); }
        catch (Exception ex) { ReportFrameError(ex); return false; }
        Interlocked.Increment(ref _framesReceived);
        bool delivered = false;
        try
        {
            FrameArrived?.Invoke(surface);
            delivered = true;
        }
        catch (CaptureFrameSizeMismatchException ex)
        {
            Fail(CaptureFailureKind.CaptureFormatChanged, ex.Message);
        }
        catch (Exception ex) when (DeviceLoss.IsDeviceLost(ex))
        {
            Fail(CaptureFailureKind.DeviceLost, $"Изолированный DDA: потеряно GPU-устройство ({ex.Message})");
        }
        catch (Exception ex)
        {
            Log.Error("Capture", $"Обработчик удалённого кадра упал: {ex}");
        }
        if (_failed) return false;
        try { fence.ReleaseSlot(slot); }
        catch (Exception ex) { ReportFrameError(ex); return false; }
        if (delivered)
        {
            long accepted = Interlocked.Increment(ref _framesAccepted);
            RemoteCaptureFailureBudget.NoteHealthy(accepted);
        }
        return delivered;
    }

    private void ReportFrameError(Exception error)
    {
        var kind = DeviceLoss.IsDeviceLost(error)
            ? CaptureFailureKind.DeviceLost : CaptureFailureKind.BackendUnavailable;
        ReportFailure(kind, $"Сбой передачи кадра DDA: {error.Message}", error);
    }

    private void HandleHostGone()
    {
        if (_failed) return;
        CaptureFailureKind kind = _session?.ReadFailureKind() ?? CaptureFailureKind.BackendUnavailable;
        string reason = _session?.StateText() ?? "воркер захвата завершился";
        int hr = _session?.ReadFailureHResult() ?? 0;
        if (hr < 0) ReportFailure(kind, reason, new System.Runtime.InteropServices.COMException(reason, hr));
        else Fail(kind, reason);
    }

    private void Fail(CaptureFailureKind kind, string reason) =>
        ReportFailure(kind, reason, new InvalidOperationException(reason));

    private void ReportFailure(CaptureFailureKind kind, string reason, Exception error)
    {
        if (_failed) return;
        _failed = true;
        _running = false;
        RemoteCaptureFailureBudget.NoteFailure(kind, error.HResult);
        Log.Error("Capture", $"Изолированный захват отказал ({kind}): {reason}; " +
                             $"неудач подряд {RemoteCaptureFailureBudget.ConsecutiveFailures}");
        try { _session?.RequestStop(); }
        catch (Exception ex) { Log.Warn("Capture", $"Не передана остановка после отказа DDA: {ex.Message}"); }
        try { Failed?.Invoke(new CaptureFailure(kind, error, reason, _generation)); }
        catch (Exception ex) { Log.Error("Capture", $"Ошибка обработчика отказа DDA: {ex}"); }
    }

    public void Stop()
    {
        if (_stuck && !StopCompleted) return;
        _stuck = false;
        PendingStop = null;
        var clock = Stopwatch.StartNew();
        int RemainingMs() => (int)Math.Max(0, CaptureHostPolicy.GracefulStopMs - clock.ElapsedMilliseconds);
        _running = false;
        try { _stopEvent?.Set(); }
        catch (Exception ex) { Log.Warn("Capture", $"Не передан сигнал остановки чтения DDA: {ex.Message}"); }
        _session?.RequestStop();
        var thread = _frameThread;
        _frameThread = null;
        bool threadStopped = thread is null || (thread.ThreadState & System.Threading.ThreadState.Unstarted) != 0 ||
                             thread.Join(RemainingMs());
        if (threadStopped)
        {
            _stopEvent?.Dispose();
            _stopEvent = null;
        }
        if (!threadStopped)
        {
            Log.Warn("Capture", "Поток удалённого захвата не завершился в срок");
            _stuck = true;
        }
        bool exited = _session?.StopHost(TimeSpan.FromMilliseconds(RemainingMs()),
            TimeSpan.FromMilliseconds(CaptureHostPolicy.ForcedExitMs)) ?? true;
        if (!exited)
        {
            Log.Error("Capture", "Воркер изолированного захвата не вышел за отведённое время — " +
                                 "новые воркеры в этом процессе не запускаю");
            _stuck = true;
            RemoteCaptureFailureBudget.NoteUnretiredWorker();
            RemoteCaptureFailureBudget.NoteFailure();
        }
        if (_stuck)
        {
            Task? threadExit = threadStopped ? Task.CompletedTask : _frameLoopExit?.Task;
            if (threadExit is not null)
                PendingStop = exited ? threadExit : Task.WhenAll(threadExit, _session!.WaitForExitAsync());
        }
    }

    public void Dispose()
    {
        Stop();
        if (_stuck)
        {
            // Объекты держит живой воркер: освобождать их под ним нельзя, как и DDA.
            Log.Warn("Capture", "Ресурсы изолированного захвата сохранены до выхода: воркер не завершился");
            return;
        }
        _session?.Dispose();
        _session = null;
        _device = null;
        _context = null;
    }
}

/// <summary>
/// Одна сессия с воркером: общая память, события, дочерний процесс, открытые
/// на устройстве Aura разделяемые текстуры и два fence. Создаёт и открывает всё
/// ровно один раз; на кадр — только чтение метаданных и GPU-операции.
/// </summary>
internal sealed class CaptureHostSession : IDisposable, ICaptureSlotFence
{
    private readonly CaptureHostChannel _channel;
    private CaptureHostControl _control => _channel.Control;
    private Process _process = null!;
    private readonly ID3D11Texture2D[] _slots = new ID3D11Texture2D[CaptureHostProtocol.SlotCount];
    // Ноль означает, что слот ещё не публиковался. Последовательность общая для всех слотов.
    private readonly long[] _lastProcessed = new long[CaptureHostProtocol.SlotCount];
    private ID3D11Fence? _childFence;
    private ID3D11Fence? _parentFence;
    private long _releaseValue = 1;
    private int _disposed;

    public ID3D11Device Device { get; private set; } = null!;
    public ID3D11DeviceContext Context { get; private set; } = null!;
    public ID3D11DeviceContext4 Context4 { get; private set; } = null!;
    public EventWaitHandle FrameEvent => _channel.Frame;
    public int ChildProcessId { get; private set; }
    public long AdapterLuid { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool ChildExited => _process.HasExited;
    public bool Failed => _channel.State == CaptureHostState.Failed;
    public Task WaitForExitAsync() => _process.WaitForExitAsync();

    private CaptureHostSession(CaptureHostChannel channel) => _channel = channel;

    public static CaptureHostSession Start(string monitorIdentity, int targetFps, bool captureCursor, long generation)
    {
        string name = CaptureHostSessionNames.CreateSessionName();
        var session = new CaptureHostSession(CaptureHostChannel.Create(name));
        try
        {
            session._channel.Initialize(monitorIdentity, targetFps, captureCursor, generation);
            session.LaunchWorker(name);
            session.WaitForReady();
            session.AttachGpuResources();
            return session;
        }
        catch
        {
            // Каждый полученный объект уже принадлежит сессии, в том числе
            // несколько открытых слотов при отказе посередине кольца.
            session.Dispose();
            throw;
        }
    }

    private void LaunchWorker(string name)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("путь к exe не определён");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        psi.ArgumentList.Add("--capture-host");
        psi.ArgumentList.Add(name);
        _process = Process.Start(psi) ?? throw new InvalidOperationException("воркер не запустился");
        ChildProcessId = _process.Id;
        Log.Info("Capture", $"Воркер изолированного захвата запущен, PID {ChildProcessId}");
    }

    private void WaitForReady()
    {
        bool signaled = false;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (_channel.Ready.WaitOne(100)) { signaled = true; break; }
            if (_process.HasExited) break;
        }
        CaptureHostPolicy.RequireReady(_channel.State, signaled, _process.HasExited, ReadFailureHResult());
        Width = _control.ReadInt(CaptureHostProtocol.OffWidth);
        Height = _control.ReadInt(CaptureHostProtocol.OffHeight);
        AdapterLuid = _control.ReadLong(CaptureHostProtocol.OffAdapterLuid);
        if (Width <= 0 || Height <= 0)
            throw new InvalidOperationException("Воркер вернул недопустимый размер кадра");
    }

    private void AttachGpuResources()
    {
        (Device, Context) = CreateDeviceForLuid(AdapterLuid);
        using (var mt = Device.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        using var device1 = Device.QueryInterface<ID3D11Device1>();
        using var device5 = Device.QueryInterface<ID3D11Device5>();
        Context4 = Context.QueryInterface<ID3D11DeviceContext4>();

        nint process = _process.Handle;
        for (int i = 0; i < _slots.Length; i++)
        {
            long handle = _control.ReadLong(CaptureHostProtocol.OffRingHandleBase + i * sizeof(long));
            nint duplicate = DuplicateFromChild(process, handle);
            try { _slots[i] = device1.OpenSharedResource1<ID3D11Texture2D>(duplicate); }
            finally { CaptureHostNative.CloseSharedHandle(duplicate); }
            var desc = _slots[i].Description;
            if (desc.Width != Width || desc.Height != Height || desc.Format != Format.B8G8R8A8_UNorm)
                throw new InvalidOperationException($"Формат разделяемой текстуры воркера в слоте {i} не совпал с заявленным");
        }

        nint childFence = DuplicateFromChild(process, _control.ReadLong(CaptureHostProtocol.OffChildFenceHandle));
        try { _childFence = device5.OpenSharedFence(childFence); }
        finally { CaptureHostNative.CloseSharedHandle(childFence); }

        _parentFence = device5.CreateFence(1, FenceFlags.Shared);
        nint localHandle = _parentFence.CreateSharedHandle(null, null!);
        try { _channel.PublishAttachment(DuplicateIntoChild(process, localHandle)); }
        finally { CaptureHostNative.CloseSharedHandle(localHandle); }
    }

    private static IntPtr DuplicateFromChild(IntPtr childProcess, long childHandle) =>
        Duplicate(childProcess, (nint)childHandle, CaptureHostNative.GetCurrentProcess());

    private static IntPtr DuplicateIntoChild(IntPtr childProcess, IntPtr parentHandle) =>
        Duplicate(CaptureHostNative.GetCurrentProcess(), parentHandle, childProcess);

    private static IntPtr Duplicate(IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess)
    {
        if (!CaptureHostNative.DuplicateHandle(sourceProcess, sourceHandle, targetProcess,
                out IntPtr duplicate, 0, false, CaptureHostNative.DuplicateSameAccess))
            throw new InvalidOperationException($"DuplicateHandle не удался: код {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        return duplicate;
    }

    private static (ID3D11Device, ID3D11DeviceContext) CreateDeviceForLuid(long luid)
    {
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; ; a++)
        {
            var next = factory.EnumAdapters1(a, out IDXGIAdapter1 adapter);
            if (next == Vortice.DXGI.ResultCode.NotFound) break;
            next.CheckError();
            using (adapter)
            {
                if (adapter.Description.Luid != luid) continue;
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown,
                    DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                    [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                    out ID3D11Device device, out _, out ID3D11DeviceContext context).CheckError();
                return (device, context);
            }
        }
        throw new InvalidOperationException($"Адаптер воркера LUID 0x{luid:X16} не найден в Aura");
    }

    public ID3D11Texture2D SlotTexture(int slot) => _slots[slot];
    public long LastProcessedSequence(int slot) => _lastProcessed[slot];
    public void MarkProcessed(int slot, long sequence) => _lastProcessed[slot] = sequence;
    public long ReadSlotSequence(int slot) => _control.ReadSlotLong(slot, CaptureHostProtocol.SlotOffSequence);
    public long ReadSlotTimestamp(int slot) => _control.ReadSlotLong(slot, CaptureHostProtocol.SlotOffTimestamp);
    public long ReadSlotPublishedFence(int slot) => _control.ReadSlotLong(slot, CaptureHostProtocol.SlotOffPublishedFence);

    public CaptureCursorWire ReadCursorWire(int slot) => new(
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffCursorMode),
        (CaptureCursorWireFlags)_control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffCursorFlags),
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffCursorX),
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffCursorY),
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffShapeKind),
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffShapeWidth),
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffShapeHeight),
        _control.ReadSlotInt(slot, CaptureHostProtocol.SlotOffShapeLength));

    public DdaCursorShape? ReadCursorShape(int slot, in CaptureCursorWire wire)
    {
        if (wire.ShapeLength <= 0) return null;
        if (wire.ShapeLength > CaptureHostProtocol.SlotShapeCapacity) return null;
        if (wire.ShapeKind is not ((int)DdaCursorShapeKind.Monochrome or (int)DdaCursorShapeKind.Color or (int)DdaCursorShapeKind.MaskedColor))
            return null;
        if (wire.ShapeWidth is < 1 or > DdaCursorShape.MaximumDimension ||
            wire.ShapeHeight is < 1 or > DdaCursorShape.MaximumDimension)
            return null;
        int expected = wire.ShapeWidth * wire.ShapeHeight * 4;
        if (wire.ShapeLength != expected) return null;
        var pixels = new byte[wire.ShapeLength];
        _control.ReadShape(slot, wire.ShapeLength, pixels);
        return new DdaCursorShape((DdaCursorShapeKind)wire.ShapeKind, wire.ShapeWidth, wire.ShapeHeight, pixels);
    }

    public void WaitChildFence(long published) => Context4.Wait(_childFence!, (ulong)published);

    public void ReleaseSlot(int slot)
    {
        long value = ++_releaseValue;
        Context4.Signal(_parentFence!, (ulong)value);
        _control.WriteSlotLong(slot, CaptureHostProtocol.SlotOffReleasedFence, value);
    }

    public CaptureDiagnosticsSnapshot? ReadRelayedDiagnostics(long nowQpc)
    {
        long lastProgress = _control.ReadLong(CaptureHostProtocol.OffLastLoopProgressQpc);
        if (lastProgress <= 0) return null;
        return new CaptureDiagnosticsSnapshot(
            "RemoteDesktopDuplication",
            (DdaCapturePhase)_control.ReadInt(CaptureHostProtocol.OffPhase),
            lastProgress,
            lastProgress,
            _control.ReadLong(CaptureHostProtocol.OffLoopSequence),
            _control.ReadLong(CaptureHostProtocol.OffFramesReceived),
            _control.ReadLong(CaptureHostProtocol.OffFramesAccepted),
            _control.ReadInt(CaptureHostProtocol.OffLastHResult),
            ManagedThreadId: 0,
            NativeThreadId: 0,
            _control.ReadLong(CaptureHostProtocol.OffGeneration),
            _control.ReadUtf16(CaptureHostProtocol.OffMonitorIdentity, CaptureHostProtocol.MonitorIdentityBytes),
            nowQpc);
    }

    public double HeartbeatAgeSeconds()
    {
        long heartbeat = _control.ReadLong(CaptureHostProtocol.OffHeartbeatQpc);
        return heartbeat <= 0 ? double.MaxValue :
            (Stopwatch.GetTimestamp() - heartbeat) / (double)Stopwatch.Frequency;
    }

    public int ReadFailureHResult() => _control.ReadInt(CaptureHostProtocol.OffFailureHResult);

    public CaptureFailureKind ReadFailureKind()
    {
        if (_control.ReadInt(CaptureHostProtocol.OffState) != (int)CaptureHostState.Failed)
            return CaptureFailureKind.BackendUnavailable;
        int value = _control.ReadInt(CaptureHostProtocol.OffFailureKind);
        return Enum.IsDefined(typeof(CaptureFailureKind), value)
            ? (CaptureFailureKind)value
            : CaptureFailureKind.BackendUnavailable;
    }

    public string StateText()
    {
        var state = (CaptureHostState)_control.ReadInt(CaptureHostProtocol.OffState);
        return state switch
        {
            CaptureHostState.Failed => "воркер захвата сообщил об отказе",
            CaptureHostState.Ended => "воркер захвата завершил работу",
            _ => "воркер захвата неожиданно завершился"
        };
    }

    public void RequestStop()
    {
        try { _channel.MarkStopping(); }
        catch (Exception ex) { Log.Warn("Capture", $"Не записано состояние остановки DDA: {ex.Message}"); }
        try { _channel.Stop.Set(); }
        catch (Exception ex) { Log.Warn("Capture", $"Не передан сигнал остановки DDA: {ex.Message}"); }
    }

    /// <summary>Ограниченное ожидание выхода воркера; не вышедший убивается и ожидается ещё раз.</summary>
    public bool StopHost(TimeSpan graceful, TimeSpan afterKill)
    {
        RequestStop();
        bool exited;
        try { exited = _process.WaitForExit((int)graceful.TotalMilliseconds); }
        catch (Exception ex) { exited = false; Log.Warn("Capture", $"Не подтверждён выход DDA: {ex.Message}"); }
        if (!exited)
        {
            Log.Warn("Capture", "Воркер захвата не вышел штатно — завершаю принудительно");
            try { _process.Kill(); }
            catch (Exception ex) { Log.Warn("Capture", $"Принудительное завершение DDA не удалось: {ex.Message}"); }
            try { exited = _process.WaitForExit((int)afterKill.TotalMilliseconds); }
            catch (Exception ex) { exited = false; Log.Warn("Capture", $"Не подтверждена принудительная остановка DDA: {ex.Message}"); }
        }
        return exited;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_process is not null)
        {
            bool exited;
            try { exited = _process.HasExited; }
            catch (Exception ex)
            {
                exited = false;
                Log.Warn("Capture", $"Не подтверждено завершение процесса DDA: {ex.Message}");
            }
            if (!exited && !StopHost(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(CaptureHostPolicy.ForcedExitMs)))
            {
                RemoteCaptureFailureBudget.NoteUnretiredWorker();
                Log.Error("Capture", $"Воркер DDA {ChildProcessId} не завершился при откате запуска");
            }
        }
        foreach (var slot in _slots) slot?.Dispose();
        _parentFence?.Dispose();
        _childFence?.Dispose();
        Context4?.Dispose();
        Context?.Dispose();
        Device?.Dispose();
        _channel.Dispose();
        _process?.Dispose();
    }
}
