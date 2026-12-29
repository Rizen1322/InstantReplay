using Aura.Core.Capture.GameHook;
using Aura.Core.Logging;
using Aura.Core.Diagnostics;
using Vortice.Direct3D11;

namespace Aura.Core.Capture;

/// <summary>
/// Захват монитора + Minecraft OpenGL bridge на общем D3D11 device.
///
/// Монитор пишется через WGC только там, где рамку записи можно убрать
/// (<see cref="ScreenCaptureFactory.WgcAllowed"/>, Windows 11). На Windows 10 у
/// WGC жёлтая рамка неотключаемая, поэтому монитор там берётся через Desktop
/// Duplication, как и обычная запись. Раньше гибрид всегда брал WGC, и на
/// Windows 10 при запуске Minecraft появлялась рамка.
/// </summary>
internal sealed class MinecraftGameCaptureSource : IScreenCapture, ICaptureDiagnostics
{
    private readonly GameCaptureTarget _target;
    private readonly IScreenCapture _monitor;
    private readonly string _monitorName;
    private MinecraftCaptureRouter? _router;
    private OpenGlGameFrameBridge? _bridge;
    private ForegroundWindowWatcher? _foregroundWatcher;
    private int _monitorIndex;
    private int _targetFps;
    private bool _captureCursor;
    private long _generation;
    private long _monitorSequence;
    private long _framesAccepted;
    private bool _prepared;
    private bool _started;
    private bool _disposed;

    public MinecraftGameCaptureSource(in GameCaptureTarget target, string? monitorIdentity = null)
    {
        _target = target;
        if (ScreenCaptureFactory.WgcAllowed)
        {
            _monitor = new ScreenCaptureSource(target.MonitorIndex, monitorIdentity);
            _monitorName = "WGC-monitor";
        }
        else
        {
            _monitor = ScreenCaptureFactory.CreateDdaMonitor(monitorIdentity);
            _monitorName = "DDA-monitor";
        }
        _monitor.FrameArrived += OnMonitorFrame;
        _monitor.Failed += failure => Failed?.Invoke(failure);
    }

    public ID3D11Device D3DDevice => _monitor.D3DDevice;
    public bool StopCompleted => _monitor.StopCompleted;
    public Task? PendingStop => _monitor.PendingStop;
    public ID3D11DeviceContext D3DContext => _monitor.D3DContext;
    public int Width => _monitor.Width;
    public int Height => _monitor.Height;
    // Счётчик активного маршрута. Кадры резервного монитора не должны
    // маскировать тишину игры или удваивать частоту входа в гибридном режиме.
    public long FramesReceived => FramesAccepted;
    internal long MonitorFrames => _monitor.FramesReceived;
    internal int? HostProcessId => (_monitor as RemoteDesktopDuplicationSource)?.HostProcessId;
    internal long GameFrames => _bridge?.FramesUploaded ?? 0;
    internal string RouteLabel => _router?.Current.Route switch
    {
        GameCaptureRoute.GameLive => "OpenGL-game-live",
        GameCaptureRoute.GamePending => "OpenGL-game-pending",
        _ => _monitorName
    };
    public long FramesAccepted => Interlocked.Read(ref _framesAccepted);
    public long InvalidCursorShapes => _monitor.InvalidCursorShapes + (_bridge?.InvalidCursorShapes ?? 0);

    internal CaptureRouteProbeDiagnostics GetRouteDiagnostics()
    {
        GameCaptureRouteState route = _router?.Current ?? GameCaptureRoutePolicy.CreateInitial();
        OpenGlGameBridgeDiagnostics bridge = _bridge?.GetDiagnostics() ?? default;
        return new CaptureRouteProbeDiagnostics(
            route.Route,
            _generation,
            _target.Revision,
            route.Epoch,
            bridge.HookHeartbeatAgeMilliseconds,
            bridge.FramesIssued,
            bridge.FramesMapped,
            FramesAccepted,
            bridge.FramesRejected,
            bridge.FramesUploaded,
            bridge.State,
            bridge.Error);
    }

    /// <summary>
    /// Диагностика мониторной части. На Windows 10 это Desktop Duplication, и сторож
    /// должен видеть его фазу так же, как у обычного DDA-захвата.
    /// </summary>
    public bool TryGetDiagnostics(out CaptureDiagnosticsSnapshot snapshot)
    {
        if (_monitor is ICaptureDiagnostics diagnostics)
            return diagnostics.TryGetDiagnostics(out snapshot);
        snapshot = CaptureDiagnosticsSnapshot.Empty;
        return false;
    }

    public event Action<CapturedSurface>? FrameArrived;
    public event Action<CaptureFailure>? Failed;

    public void Prepare(int monitorIndex, int targetFps, bool captureCursor, long generation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_prepared) throw new InvalidOperationException("Minecraft capture уже подготовлен");
        if (monitorIndex != _target.MonitorIndex)
            throw new ArgumentException("Minecraft target находится на другом мониторе", nameof(monitorIndex));

        _monitorIndex = monitorIndex;
        _targetFps = targetFps;
        _captureCursor = captureCursor;
        _generation = generation;
        _monitor.Prepare(monitorIndex, targetFps, captureCursor, generation);

        bool foreground = IsTargetForeground();
        _router = new MinecraftCaptureRouter(_target.Revision, foreground);
        GameCaptureRouteState route = _router.Current;
        _bridge = new OpenGlGameFrameBridge(
            D3DDevice,
            D3DContext,
            _target,
            Width,
            Height,
            targetFps,
            captureCursor,
            generation,
            route.Epoch);
        _bridge.FrameArrived += OnGameFrame;
        _bridge.Failed += OnBridgeFailure;
        _bridge.SetRoute(route.Epoch, foreground);

        _foregroundWatcher = new ForegroundWindowWatcher(_target.Hwnd);
        _foregroundWatcher.ForegroundChanged += OnForegroundChanged;
        _foregroundWatcher.TargetClosed += OnTargetClosed;
        _prepared = true;
    }

    public void Start()
    {
        if (!_prepared || _router is null || _bridge is null || _foregroundWatcher is null)
            throw new InvalidOperationException("Minecraft capture не подготовлен");
        if (_started) throw new InvalidOperationException("Minecraft capture уже запущен");

        _started = true;
        try
        {
            _monitor.Start();
            _foregroundWatcher.Start();
            _bridge.Start();
        }
        catch
        {
            Stop();
            throw;
        }
        Log.Info(
            "Capture",
            $"Гибридный Minecraft capture запущен: {_monitorName} + OpenGL hook, " +
            $"PID {_target.ProcessId}, revision {_target.Revision}");
    }

    private void OnMonitorFrame(CapturedSurface surface)
    {
        MinecraftCaptureRouter? router = _router;
        if (!_started || router is null) return;
        long sequence = Interlocked.Increment(ref _monitorSequence);
        if (!router.TryAdmitMonitor(sequence, out HybridCaptureFrameToken token)) return;

        Interlocked.Increment(ref _framesAccepted);
        FrameArrived?.Invoke(surface with
        {
            TargetRevision = 0,
            Scope = CaptureSurfaceScope.Monitor,
            RouteEpoch = token.RouteEpoch
        });
    }

    private void OnGameFrame(OpenGlGameFrame frame)
    {
        MinecraftCaptureRouter? router = _router;
        if (!_started || router is null) return;
        GameCaptureRouteState before = router.Current;
        if (!router.TryAdmitGame(
                frame.RouteEpoch,
                frame.TargetRevision,
                frame.Sequence,
                out HybridCaptureFrameToken token))
        {
            return;
        }

        Interlocked.Increment(ref _framesAccepted);
        GameCaptureRouteState after = router.Current;
        if (after != before)
            Log.Info("Capture", $"Minecraft route -> {after.Route}, epoch {after.Epoch}");
        FrameArrived?.Invoke(new CapturedSurface(
            frame.Texture,
            frame.Timestamp100ns,
            _generation,
            frame.Cursor,
            CaptureSurfaceScope.GameWindow,
            _target.Revision,
            token.RouteEpoch));
    }

    private void OnForegroundChanged(bool foreground)
    {
        MinecraftCaptureRouter? router = _router;
        OpenGlGameFrameBridge? bridge = _bridge;
        if (!_started || router is null || bridge is null) return;

        GameCaptureRouteState before = router.Current;
        GameCaptureRouteState route = router.ObserveForeground(
            foreground,
            foreground ? _target.Revision : 0);
        if (route != before)
        {
            bridge.SetRoute(route.Epoch, foreground);
            Log.Info(
                "Capture",
                $"Minecraft route -> {route.Route}, epoch {route.Epoch}, foreground={foreground}");
        }
    }

    private void OnBridgeFailure(Exception error)
    {
        _router?.ObserveHookFailure();
        Log.Warn("Capture", $"Minecraft OpenGL hook: {error.Message}");
        Failed?.Invoke(new CaptureFailure(
            CaptureFailureKind.BackendUnavailable,
            error,
            "Minecraft OpenGL hook недоступен",
            _generation,
            _target.Revision));
    }

    private void OnTargetClosed()
    {
        var error = new InvalidOperationException("Minecraft target закрыт");
        Failed?.Invoke(new CaptureFailure(
            CaptureFailureKind.CaptureTargetClosed,
            error,
            error.Message,
            _generation,
            _target.Revision));
    }

    private bool IsTargetForeground()
    {
        nint foreground = GameHookNativeMethods.GetForegroundWindow();
        nint root = foreground == 0
            ? 0
            : GameHookNativeMethods.GetAncestor(foreground, GameHookNativeMethods.GaRoot);
        if (root == 0) root = foreground;
        return root == _target.Hwnd;
    }

    public void Stop()
    {
        if (!_prepared)
        {
            if (_monitor.PendingStop is { IsCompletedSuccessfully: true }) _monitor.Stop();
            return;
        }
        _started = false;
        _foregroundWatcher?.Dispose();
        _foregroundWatcher = null;
        _bridge?.Dispose();
        _bridge = null;
        _monitor.Stop();
        _prepared = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _monitor.FrameArrived -= OnMonitorFrame;
        _monitor.Dispose();
        _disposed = true;
    }
}
