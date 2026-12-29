using System.Diagnostics;
using Aura.Core.Diagnostics;
using Aura.Core.Logging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Aura.Core.Capture.Host;

/// <summary>
/// Дочерний процесс изолированного захвата: <c>Aura.exe --capture-host SESSION</c>.
///
/// Внутри — тот же <see cref="DesktopDuplicationSource"/> (устройство, дупликация,
/// курсор, поворот, локальное пересоздание), но в отдельном процессе. Наружу
/// отдаётся только кольцо из трёх собственных разделяемых BGRA-текстур и
/// метаданные. Синхронизация — ID3D11Fence: воркер сигналит «кадр готов»,
/// Aura сигналит «слот свободен»; IDXGIKeyedMutex не используется.
///
/// Текстуры, NT-хендлы и fence создаются один раз за сессию. На кадр — только
/// GPU-копия и запись метаданных в общую память.
/// </summary>
internal static class CaptureHostServer
{
    public static int Run(string sessionName)
    {
        try { Log.Init(fileSuffix: "-capture-host"); }
        catch (Exception ex) { Trace.TraceError($"Инициализация журнала захвата: {ex}"); }
        try
        {
            return RunCore(sessionName);
        }
        catch (Exception ex)
        {
            Log.Error("CaptureHost", $"Воркер захвата упал: {ex}");
            return 3;
        }
        finally
        {
            Log.Info("CaptureHost", "Воркер захвата завершён");
            try { Log.Shutdown(); }
            catch (Exception ex) { Trace.TraceError($"Завершение журнала захвата: {ex}"); }
        }
    }

    private static int RunCore(string sessionName)
    {
        var channel = CaptureHostChannel.Open(sessionName);
        var control = channel.Control;
        var ring = new CaptureHostRing();
        DesktopDuplicationSource? source = null;
        CaptureHostLoop? loop = null;
        bool preparingDesktop = false;
        try
        {
            if (control.ReadInt(CaptureHostProtocol.OffMagic) != CaptureHostProtocol.Magic ||
                control.ReadInt(CaptureHostProtocol.OffVersion) != CaptureHostProtocol.Version ||
                channel.State != CaptureHostState.Starting)
            {
                Log.Warn("CaptureHost", "Неверная версия или состояние канала захвата");
                return 2;
            }

            using var parent = FindParent(control.ReadInt(CaptureHostProtocol.OffParentPid));
            if (parent is null) return 2;
            string monitor = control.ReadUtf16(CaptureHostProtocol.OffMonitorIdentity, CaptureHostProtocol.MonitorIdentityBytes);
            int fps = control.ReadInt(CaptureHostProtocol.OffTargetFps);
            bool cursor = control.ReadInt(CaptureHostProtocol.OffCaptureCursor) != 0;
            long generation = control.ReadLong(CaptureHostProtocol.OffGeneration);

            preparingDesktop = true;
            source = new DesktopDuplicationSource(monitor);
            source.Prepare(MonitorLayout.Resolve(0, monitor), fps > 0 ? fps : 60, cursor, generation);
            preparingDesktop = false;
            ring.Create(source.D3DDevice, source.D3DContext, source.Width, source.Height, generation);
            PublishReady(channel, source, ring);
            if (!channel.WaitForAttachment(parent, TimeSpan.FromSeconds(20))) return 0;
            nint parentFence = (nint)control.ReadLong(CaptureHostProtocol.OffParentFenceChildHandle);
            if (parentFence == 0) throw new InvalidOperationException("Aura не передала хендл fence");
            ring.OpenParentFence(parentFence);

            loop = new CaptureHostLoop(control, ring, channel.Frame, generation);
            StartSource(source, loop, control);
            MonitorSource(source, loop, channel, parent);
            return channel.State == CaptureHostState.Failed ? 3 : 0;
        }
        catch (Exception ex)
        {
            bool starting = channel.State == CaptureHostState.Starting;
            // HRESULT общей текстуры или fence не означает блокировку рабочего стола.
            // Отдельно передаём только ошибки получения доступа к самому DDA.
            var kind = !starting && DeviceLoss.IsDeviceLost(ex)
                ? CaptureFailureKind.DeviceLost : CaptureFailureKind.BackendUnavailable;
            Fail(control, kind, ex.ToString(), preparingDesktop || !starting ? ex : null);
            if (starting) channel.Ready.Set();
            return 3;
        }
        finally
        {
            // Поток DDA владеет и GPU-ресурсами кольца, и указателем общей памяти.
            // Таймаут ограничивает только ожидание вызывающего потока.
            var shutdown = StopAndReleaseAsync(source, ring, channel, loop);
            try
            {
                if (!shutdown.Wait(TimeSpan.FromMilliseconds(CaptureHostPolicy.GracefulStopMs - 250)))
                    Log.Warn("CaptureHost", "DDA не остановился в срок, его ресурсы оставлены потоку до выхода");
            }
            catch (AggregateException ex) { Log.Error("CaptureHost", $"Ошибка остановки воркера: {ex.GetBaseException()}"); }
        }
    }

    private static Process? FindParent(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException)
        {
            Log.Warn("CaptureHost", $"Родительский процесс {pid} уже завершён");
            return null;
        }
    }

    private static void PublishReady(CaptureHostChannel channel, DesktopDuplicationSource source, CaptureHostRing ring)
    {
        var control = channel.Control;
        control.WriteInt(CaptureHostProtocol.OffWidth, source.Width);
        control.WriteInt(CaptureHostProtocol.OffHeight, source.Height);
        control.WriteLong(CaptureHostProtocol.OffAdapterLuid, ring.AdapterLuid);
        control.WriteInt(CaptureHostProtocol.OffChildPid, Environment.ProcessId);
        for (int i = 0; i < CaptureHostProtocol.SlotCount; i++)
            control.WriteLong(CaptureHostProtocol.OffRingHandleBase + i * sizeof(long), ring.TextureHandles[i]);
        control.WriteLong(CaptureHostProtocol.OffChildFenceHandle, ring.ChildFenceHandle);
        control.WriteLong(CaptureHostProtocol.OffHeartbeatQpc, Stopwatch.GetTimestamp());
        control.WriteLong(CaptureHostProtocol.OffPublishedEpoch, 0);
        if (!control.TryTransition(CaptureHostState.Starting, CaptureHostState.Ready)) return;
        channel.Ready.Set();
        Log.Info("CaptureHost", $"Кольцо готово: {source.Width}x{source.Height}, " +
                                $"адаптер LUID 0x{ring.AdapterLuid:X16}, PID {Environment.ProcessId}");
    }

    private static void StartSource(DesktopDuplicationSource source, CaptureHostLoop loop, CaptureHostControl control)
    {
        source.FrameArrived += loop.OnFrame;
        source.Failed += failure =>
        {
            Fail(control, failure.Kind, failure.Reason, failure.Error);
            loop.RequestStop();
        };
        source.Start();
        Log.Info("CaptureHost", "Изолированный захват запущен");
    }

    private static void MonitorSource(DesktopDuplicationSource source, CaptureHostLoop loop,
        CaptureHostChannel channel, Process parent)
    {
        var watchdog = new DdaProgressWatchdog(
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(2.5), requiredConfirmations: 2,
            qpcFrequency: Stopwatch.Frequency);
        var control = channel.Control;
        while (!loop.Stopped && !channel.Stop.WaitOne(100) && !parent.HasExited)
        {
            if (!source.TryGetDiagnostics(out var snapshot)) continue;
            long now = Stopwatch.GetTimestamp();
            control.WriteLong(CaptureHostProtocol.OffHeartbeatQpc, now);
            control.WriteLong(CaptureHostProtocol.OffLoopSequence, snapshot.LoopSequence);
            control.WriteLong(CaptureHostProtocol.OffLastLoopProgressQpc, snapshot.LastLoopProgressQpc);
            control.WriteLong(CaptureHostProtocol.OffFramesReceived, snapshot.FramesReceived);
            control.WriteLong(CaptureHostProtocol.OffFramesAccepted, snapshot.FramesAccepted);
            control.WriteLong(CaptureHostProtocol.OffDroppedFrames, loop.DroppedFrames);
            control.WriteInt(CaptureHostProtocol.OffLastHResult, snapshot.LastHResult);
            control.WriteInt(CaptureHostProtocol.OffPhase, (int)snapshot.Phase);
            var verdict = watchdog.Observe(
                new DdaProgressSample(snapshot.LoopSequence, snapshot.LastLoopProgressQpc,
                    snapshot.PublishedQpc, snapshot.Phase, snapshot.Generation), now);
            if (verdict != DdaProgressVerdict.Confirmed) continue;
            Log.Error("CaptureHost", $"Поток DDA не продвигается: {snapshot.Describe(now, Stopwatch.Frequency)}");
            Fail(control, CaptureFailureKind.BackendStalled, "поток Desktop Duplication не продвигается");
            return;
        }
    }

    internal static Task StopAndReleaseAsync(IScreenCapture? source, CaptureHostRing ring, CaptureHostChannel channel,
        CaptureHostLoop? loop)
    {
        loop?.RequestStop();
        return Task.Run(async () =>
        {
            source?.Stop();
            if (source?.PendingStop is { } pending)
            {
                await pending.ConfigureAwait(false);
                source.Stop();
            }
            if (source is { StopCompleted: false })
                throw new InvalidOperationException("Выход потока DDA не подтверждён");

            try
            {
                if (loop is null) return;
                channel.Control.WriteLong(CaptureHostProtocol.OffDroppedFrames, loop.DroppedFrames);
                if (channel.State != CaptureHostState.Failed)
                    channel.Control.WriteInt(CaptureHostProtocol.OffState, (int)CaptureHostState.Ended);
                Log.Info("CaptureHost", $"Воркер остановлен, пропущено из-за занятого кольца: {loop.DroppedFrames}");
            }
            finally
            {
                try { ring.Dispose(); }
                finally
                {
                    try { source?.Dispose(); }
                    finally { channel.Dispose(); }
                }
            }
        });
    }

    private static void Fail(CaptureHostControl control, CaptureFailureKind kind, string reason, Exception? error = null)
    {
        try
        {
            control.WriteInt(CaptureHostProtocol.OffFailureKind, (int)kind);
            int hr = error?.GetBaseException() switch
            {
                SharpGen.Runtime.SharpGenException sharp => sharp.ResultCode.Code,
                Exception cause => cause.HResult,
                _ => 0
            };
            control.WriteInt(CaptureHostProtocol.OffFailureHResult, hr);
            control.WriteInt(CaptureHostProtocol.OffState, (int)CaptureHostState.Failed);
            Log.Warn("CaptureHost", $"Воркер сообщает об отказе: {kind}: {reason}");
        }
        catch (Exception ex) { Log.Error("CaptureHost", $"Не передано сообщение об отказе {kind} ({reason}): {ex}"); }
    }
}

/// <summary>Кольцо воркера: три разделяемые текстуры и два общих fence.</summary>
internal sealed unsafe class CaptureHostRing : IDisposable
{
    private int _disposed;
    public ID3D11Texture2D[] Textures { get; } = new ID3D11Texture2D[CaptureHostProtocol.SlotCount];
    public long[] TextureHandles { get; } = new long[CaptureHostProtocol.SlotCount];
    public ID3D11Fence ChildFence { get; private set; } = null!;
    public long ChildFenceHandle { get; private set; }
    public ID3D11Fence ParentFence { get; private set; } = null!;
    public long AdapterLuid { get; private set; }
    public ID3D11DeviceContext4 Context4 { get; private set; } = null!;

    public void Create(ID3D11Device device, ID3D11DeviceContext context, int width, int height, long generation)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"Воркер получил кадр недопустимого размера {width}x{height}");
        using (var dxgi = device.QueryInterface<IDXGIDevice>())
        using (IDXGIAdapter adapter = dxgi.GetAdapter())
            AdapterLuid = adapter.Description.Luid;
        using (var device5 = device.QueryInterface<ID3D11Device5>())
        {
            // Начальное значение 0: первое же Signal(1) действительно означает
            // «копия кадра завершена», а не совпадает со стартовым состоянием.
            ChildFence = device5.CreateFence(0, FenceFlags.Shared);
            ChildFenceHandle = ChildFence.CreateSharedHandle(null, null!);
        }
        Context4 = context.QueryInterface<ID3D11DeviceContext4>();
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            // NT-хендлы требуют базового флага шаринга в маске, иначе CreateTexture2D
            // отвечает E_INVALIDARG. Комбинация Shared | SharedNTHandle — штатный
            // путь шаринга под ID3D11Fence; keyed mutex не задействуется вовсе.
            MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle
        };
        for (int i = 0; i < CaptureHostProtocol.SlotCount; i++)
        {
            Textures[i] = CreateSharedTexture(device, desc, out long handle);
            TextureHandles[i] = handle;
        }
        Log.Info("CaptureHost", $"Кольцо {width}x{height} создано один раз " +
                                "(NT-shared Shared|SharedNTHandle, без keyed mutex), " +
                                $"генерация {generation}");
    }

    public void OpenParentFence(nint handle)
    {
        // ChildFence.Device — кешируемая обёртка Vortice: она тоже держит устройство,
        // поэтому освобождаем её вместе с device5, а не оставляем сборщику мусора
        try
        {
            using var childDevice = ChildFence.Device;
            using var device5 = childDevice.QueryInterface<ID3D11Device5>();
            ParentFence = device5.OpenSharedFence(handle);
        }
        finally { CaptureHostNative.CloseSharedHandle(handle); }
    }

    private static ID3D11Texture2D CreateSharedTexture(ID3D11Device device, Texture2DDescription desc, out long handle)
    {
        ID3D11Texture2D texture = device.CreateTexture2D(desc);
        try
        {
            using var resource = texture.QueryInterface<IDXGIResource1>();
            handle = (long)resource.CreateSharedHandle(null,
                Vortice.DXGI.SharedResourceFlags.Read | Vortice.DXGI.SharedResourceFlags.Write, null);
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Context4?.Dispose();
            ParentFence?.Dispose();
            ChildFence?.Dispose();
            foreach (var texture in Textures) texture?.Dispose();
        }
        finally
        {
            foreach (long handle in TextureHandles) CaptureHostNative.CloseSharedHandle((nint)handle);
            CaptureHostNative.CloseSharedHandle((nint)ChildFenceHandle);
        }
    }
}

/// <summary>Обработчик кадров воркера: выбрать слот, скопировать на GPU, опубликовать.</summary>
internal sealed unsafe class CaptureHostLoop
{
    private const int SlotOffSequence = CaptureHostProtocol.SlotOffSequence;
    private const int SlotOffTimestamp = CaptureHostProtocol.SlotOffTimestamp;
    private const int SlotOffPublishedFence = CaptureHostProtocol.SlotOffPublishedFence;
    private const int SlotOffReleasedFence = CaptureHostProtocol.SlotOffReleasedFence;

    private readonly CaptureHostControl _control;
    private readonly CaptureHostRing _ring;
    private readonly EventWaitHandle _frameReady;
    private readonly long _generation;
    private readonly long[] _lastReleasedSeen = new long[CaptureHostProtocol.SlotCount];
    private long _fenceValue;
    private long _sequence;
    private long _droppedFrames;
    private CaptureCursorUpdate _pendingCursor;
    private bool _hasPendingCursor;
    private volatile bool _stopped;

    public CaptureHostLoop(CaptureHostControl control, CaptureHostRing ring,
        EventWaitHandle frameReady, long generation)
    {
        _control = control;
        _ring = ring;
        _frameReady = frameReady;
        _generation = generation;
    }

    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public bool Stopped => _stopped;
    public void RequestStop() => _stopped = true;

    public void OnFrame(CapturedSurface surface)
    {
        if (_stopped) return;
        CaptureCursorUpdate cursor = _hasPendingCursor
            ? MergeCursor(_pendingCursor, surface.Cursor)
            : surface.Cursor;

        int slot = -1;
        long released = 0;
        for (int i = 0; i < CaptureHostProtocol.SlotCount; i++)
        {
            long value = _control.ReadSlotLong(i, SlotOffReleasedFence);
            if (value > _lastReleasedSeen[i])
            {
                slot = i;
                released = value;
                break;
            }
        }
        if (slot < 0)
        {
            _pendingCursor = cursor;
            _hasPendingCursor = true;
            Interlocked.Increment(ref _droppedFrames);
            return;
        }
        _hasPendingCursor = false;
        _pendingCursor = default;
        _lastReleasedSeen[slot] = released;

        // Метаданные и форма курсора — до публикации fence/события: потребитель
        // читает их только после того, как увидит «кадр готов».
        DdaCursorShape? shape = cursor.Shape;
        int shapeLength = shape is null ? 0 : Math.Min(shape.Pixels.Length, CaptureHostProtocol.SlotShapeCapacity);
        if (shape is not null && shapeLength == shape.Pixels.Length)
            _control.WriteShape(slot, shape.Pixels);
        else if (shape is not null)
            shapeLength = 0;

        CaptureCursorWire wire = CaptureCursorWire.From(cursor, shapeLength);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffCursorMode, wire.Mode);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffCursorFlags, (int)wire.Flags);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffCursorX, wire.X);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffCursorY, wire.Y);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffShapeKind, wire.ShapeKind);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffShapeWidth, wire.ShapeWidth);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffShapeHeight, wire.ShapeHeight);
        _control.WriteSlotInt(slot, CaptureHostProtocol.SlotOffShapeLength, wire.ShapeLength);
        _control.WriteSlotLong(slot, SlotOffTimestamp, surface.Timestamp);

        // Потребитель не должен читать слот, пока мы в него пишем: ждём на GPU
        // освобождения слота его fence-значением.
        _ring.Context4.Wait(_ring.ParentFence, (ulong)released);
        _ring.Context4.CopyResource(_ring.Textures[slot], surface.Texture);
        long published = Interlocked.Increment(ref _fenceValue);
        _ring.Context4.Signal(_ring.ChildFence, (ulong)published);

        _control.WriteSlotLong(slot, SlotOffPublishedFence, published);
        _control.WriteSlotLong(slot, SlotOffSequence, Interlocked.Increment(ref _sequence));
        Interlocked.MemoryBarrier();
        _frameReady.Set();
    }

    private static CaptureCursorUpdate MergeCursor(
        in CaptureCursorUpdate older,
        in CaptureCursorUpdate newer)
    {
        if (newer.Mode != CaptureCursorMode.Separate ||
            older.Mode != CaptureCursorMode.Separate ||
            newer.ResetState)
        {
            return newer;
        }

        bool reset = older.ResetState;
        bool hasPos = older.HasPosition || newer.HasPosition;
        int x = newer.HasPosition ? newer.X : older.X;
        int y = newer.HasPosition ? newer.Y : older.Y;
        bool newerKnowsVis = newer.HasPosition || newer.HasVisibility;
        bool olderKnowsVis = older.HasPosition || older.HasVisibility;
        bool visible = newerKnowsVis ? newer.Visible : older.Visible;
        bool hasVis = (olderKnowsVis || newerKnowsVis) && !hasPos;
        DdaCursorShape? shape = newer.Shape ?? older.Shape;
        return new CaptureCursorUpdate(
            CaptureCursorMode.Separate,
            hasPos,
            visible,
            x,
            y,
            shape,
            reset,
            hasVis);
    }
}
