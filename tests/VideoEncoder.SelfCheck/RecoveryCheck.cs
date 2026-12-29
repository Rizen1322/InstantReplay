using System.Reflection;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Capture.Host;
using Aura.Core.Capture.GameHook;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Vortice.Direct3D11;

// Только синтетика. Конструктор движка заменён короткой фикстурой, чтобы не
// опрашивать окна пользователя и не запускать захват или аудиоустройства.
internal static class RecoveryCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Set(object o, string key, object value) =>
        o.GetType().GetField(key, Private)!.SetValue(o, value);
    private static object? Get(object o, string key) => o.GetType().GetField(key, Private)!.GetValue(o);
    private static object? Call(ReplayEngine engine, string name, params object?[] args) =>
        typeof(ReplayEngine).GetMethod(name, Private)!.Invoke(engine, args);

    public static void Run()
    {
        Watchdog();
        StartRollback();
        using (var encoder = new VideoEncoder())
        {
            encoder.RequestRecordingKeyframe(20);
            encoder.RequestKeyframe();
            if (encoder.TakeRecordingKeyframe(19) || !encoder.TakeRecordingKeyframe(20) || encoder.TakeRecordingKeyframe(21))
                throw new Exception("A stale input or replay request consumed the recording keyframe");
        }
        MftInputs();
        MftReturnFailure();
        MftLifetimeCheck.Run();
        GpuSchedulingCheck.Run();
        CaptureRestart();
        InnerStopDeadline();
        DesktopFrameReleaseCheck.Run();
        CaptureHostLifecycle();
        ClosedRoute();
        FenceFailure(wait: true);
        FenceFailure(wait: false);
        Console.WriteLine("PASS: watchdog startup and keyframe, pending writers, DDA and WGC callbacks, Wait/Signal failures");
    }

    // Указатель остаётся валидным до последнего чтения. После команды Stop
    // запоздалое переключение не должно снова запрашивать кадры.
    private static unsafe void ClosedRoute()
    {
        var bridge = (OpenGlGameFrameBridge)RuntimeHelpers.GetUninitializedObject(typeof(OpenGlGameFrameBridge));
        Set(bridge, "_identitySync", new object());
        Set(bridge, "_viewSync", new object());
        GameHookHeader header = default;
        Set(bridge, "_framePointer", Pointer.Box(&header, typeof(byte*)));
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset);
        Set(bridge, "_controlEvent", signal);
        bridge.SetRoute(3, true);
        if (header.Command != GameHookCommand.Capture || header.RouteEpoch != 3 || !signal.WaitOne(0))
            throw new Exception("Active OpenGL route did not signal");
        Set(bridge, "_disposed", true);
        header.Command = GameHookCommand.Stop;
        bridge.SetRoute(4, true);
        if (header.Command != GameHookCommand.Stop || header.RouteEpoch != 3 || signal.WaitOne(0))
            throw new Exception("Delayed route change overrode OpenGL shutdown");
        Console.WriteLine("PASS: delayed OpenGL route does not overwrite Stop or signal a closing event");
    }

    private static unsafe void MftReturnFailure()
    {
        using var tracked = new MftTrackedSamples();
        int failures = 0;
        Exception? original = null;
        var observerError = new Exception("Synthetic observer failure");
        tracked.CallbackFailed += error =>
        {
            failures++;
            original = error;
            throw observerError;
        };
        void** table = stackalloc void*[7];
        table[6] = (delegate* unmanaged[Stdcall]<nint, nint*, int>)&FailedGetObject;
        nint result = (nint)(&table);
        nint callback = (nint)Get(tracked, "_callback")!;
        var invoke = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)callback)[4];
        if (invoke(callback, result) != 0 || invoke(callback, result) != 0 ||
            failures != 1 || original?.HResult != unchecked((int)0x80004005) ||
            tracked.CallbackError != observerError || tracked.ReleasedCount != 0)
            throw new Exception("MFT callback hid a sample failure, repeated it, or released a missing slot");
        Console.WriteLine("PASS: failed MFT GetObject is reported once, exceptions stay inside the managed callback");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int FailedGetObject(nint result, nint* value)
    {
        *value = 0;
        return unchecked((int)0x80004005);
    }

    private static void CaptureHostLifecycle()
    {
        // Именованные объекты существуют только в этой пробе. Ни воркер,
        // ни захват экрана не запускаются.
        string failed = CaptureHostSessionNames.CreateSessionName();
        string mapping = CaptureHostSessionNames.Mapping(failed);
        using (MemoryMappedFile.CreateNew(mapping, CaptureHostProtocol.MappingBytes))
        {
            try
            {
                using var unused = CaptureHostChannel.Open(failed);
                throw new Exception("Worker opened a session without its events");
            }
            catch (WaitHandleCannotBeOpenedException) { }
        }
        try
        {
            using var leaked = MemoryMappedFile.OpenExisting(mapping);
            throw new Exception("Failed IPC startup leaked its mapping");
        }
        catch (FileNotFoundException) { }

        using var syntheticParent = System.Diagnostics.Process.GetCurrentProcess();
        foreach (bool failedState in new[] { false, true })
        {
            string name = CaptureHostSessionNames.CreateSessionName();
            using var parent = CaptureHostChannel.Create(name);
            parent.Initialize("Synthetic", 120, true, 17);
            using var worker = CaptureHostChannel.Open(name);
            var control = worker.Control;
            if (worker.State != CaptureHostState.Starting || control.ReadInt(CaptureHostProtocol.OffTargetFps) != 120 ||
                control.ReadLong(CaptureHostProtocol.OffGeneration) != 17)
                throw new Exception("Missing capture request metadata");
            control.WriteInt(CaptureHostProtocol.OffState, (int)CaptureHostState.Ready);
            parent.Stop.Set();
            if (worker.WaitForAttachment(syntheticParent, TimeSpan.Zero))
                throw new Exception("Worker attached after cancellation");
            try
            {
                worker.WaitForAttachment(syntheticParent, TimeSpan.Zero);
                throw new Exception("An unattached worker ignored its deadline");
            }
            catch (TimeoutException) { }
            parent.PublishAttachment(31);
            if (!worker.WaitForAttachment(syntheticParent, TimeSpan.Zero) ||
                control.ReadLong(CaptureHostProtocol.OffParentFenceChildHandle) != 31 ||
                control.ReadSlotLong(2, CaptureHostProtocol.SlotOffReleasedFence) != 1)
                throw new Exception("Initial fence was not visible when the worker attached");
            if (failedState)
            {
                control.WriteInt(CaptureHostProtocol.OffState, (int)CaptureHostState.Failed);
                parent.MarkStopping();
                try
                {
                    parent.PublishAttachment(32);
                    throw new Exception("A late attachment replaced the terminal failure");
                }
                catch (InvalidOperationException) { }
                if (control.ReadLong(CaptureHostProtocol.OffParentFenceChildHandle) != 31)
                    throw new Exception("A late attachment replaced the original fence");
            }
            else parent.MarkStopping();
            var source = new SlowCapture(deferred: true);
            var ring = new CaptureHostRing();
            var loop = new CaptureHostLoop(control, ring, worker.Frame, 17);
            var shutdown = CaptureHostServer.StopAndReleaseAsync(source, ring, worker, loop);
            try
            {
                if (!source.Stopping.Task.Wait(3000) || shutdown.Wait(20) || !loop.Stopped ||
                    worker.Frame.SafeWaitHandle.IsClosed || source.Disposed)
                    throw new Exception("The worker released shared resources before the final DDA callback returned");
                control.WriteLong(CaptureHostProtocol.OffLoopSequence, 7);
                if (parent.Control.ReadLong(CaptureHostProtocol.OffLoopSequence) != 7)
                    throw new Exception("The pending callback lost access to the shared mapping");
            }
            finally { source.Finish.TrySetResult(); }
            shutdown.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            if (!worker.Frame.SafeWaitHandle.IsClosed || source.DisposeCount != 1 ||
                parent.State != (failedState ? CaptureHostState.Failed : CaptureHostState.Ended))
                throw new Exception("Late capture release lost the original failure or did not close the channel");
        }
        Console.WriteLine("PASS: capture IPC rollback, cancellation, deadline, delayed shutdown and original failure state");
    }

    private static void InnerStopDeadline()
    {
        const string output = "Synthetic DDA output";
        const long generation = 101;
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new DesktopDuplicationSource(output);
        Set(source, "_generation", generation);
        Set(source, "_threadStuck", true);
        Set(source, "_threadFinished", exit.Task);
        CaptureDiagnosticsSnapshot empty = default;
        if (empty.HasData || string.IsNullOrEmpty(empty.Describe(0, 1)))
            throw new Exception("Default diagnostics were treated as a valid DDA publication");
        Set(source, "_publishedPhase", (int)DdaCapturePhase.Acquire);
        Set(source, "_publishedGeneration", generation - 1);
        Set(source, "_publishedMonitorDeviceId", "Stale synthetic output");
        Set(source, "_diagnosticsSequence", 4L);
        if (!source.TryGetDiagnostics(out var valid) || !valid.HasData ||
            source.TryReadPublishedDiagnostics(2, out var changed) || changed.HasData)
            throw new Exception("DDA accepted a changed publication or lost a complete one");
        Set(source, "_diagnosticsSequence", 5L);
        if (source.TryGetDiagnostics(out var busy) || busy.HasData)
            throw new Exception("DDA accepted a partially written diagnostic publication");
        source.MarkOutputHeld("Synthetic timeout");
        if (!HeldCaptureOutputs.IsHeld(output, out var held) || held.Generation != generation ||
            held.DiagnosticContext is not null || HeldCaptureOutputs.IsHeld("Stale synthetic output"))
            throw new Exception("DDA lost the actual monitor/generation when diagnostic publication was busy");
        Set(source, "_diagnosticsSequence", 6L);
        source.Stop();
        if (source.StopCompleted || source.PendingStop != exit.Task || !HeldCaptureOutputs.IsHeld(output))
            throw new Exception("DDA released a live output");
        exit.SetResult();
        source.Stop();
        if (!source.StopCompleted || source.PendingStop != null || HeldCaptureOutputs.IsHeld(output))
            throw new Exception("DDA did not release a stopped output");

        var wgc = (WgcCaptureSession)RuntimeHelpers.GetUninitializedObject(typeof(WgcCaptureSession));
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(wgc, "_pendingCallbacks", finished);
        if (wgc.StopCompleted) throw new Exception("WGC completion reported before the last callback");
        typeof(WgcCaptureSession).GetMethod("OnFrameArrived", Private)!.Invoke(wgc, [null, new object()]);
        if (!wgc.StopCompleted || !finished.Task.IsCompletedSuccessfully)
            throw new Exception("WGC callback did not signal completion on a stopped session");
    }

    private static ReplayEngine Engine(PipelineSession pipeline, ReaderWriterLockSlim gate)
    {
        var engine = (ReplayEngine)RuntimeHelpers.GetUninitializedObject(typeof(ReplayEngine));
        Set(engine, "_pipeline", pipeline);
        Set(engine, "_frameGate", gate);
        Set(engine, "_writerTasks", new HashSet<Task>());
        Type rescued = typeof(ReplayEngine).GetField("_rescued", Private)!.FieldType;
        Set(engine, "_rescued", Activator.CreateInstance(rescued)!);
        Set(engine, "_videoBuffer", new ReplayVideoBuffer());
        Set(engine, "_audioBuffer", new ReplayAudioBuffer());
        Set(engine, "_wdSlowWindows", new Queue<DateTime>());
        foreach (var name in new[] { "_writerTasksSync", "_rescueSync", "_captureTargetSync", "_stateSync", "_statsSync" })
            Set(engine, name, new object());
        return engine;
    }

    private static void Watchdog()
    {
        using var gate = new ReaderWriterLockSlim();
        using var encoder = new VideoEncoder();
        var engine = Engine(new PipelineSession(1) { Encoder = encoder }, gate);
        bool Wedged() => (bool)Call(engine, "EncoderWedged", 0d, false)!;
        void Elapse() => Set(engine, "_wdEncodedAt", DateTime.UtcNow.AddMinutes(-2));
        try
        {
            Elapse();
            if (Wedged()) throw new Exception("No input should not start a deadline");
            encoder.FramesSubmitted = 1;
            if (Wedged()) throw new Exception("No grace period after first submission");
            Elapse();
            encoder.FramesSubmitted = 900;
            if (!Wedged()) throw new Exception("A silent encoder escaped the first-output watchdog");
            encoder.FramesEncoded = 1;
            if (Wedged()) throw new Exception("No grace period for the first keyframe");
            Elapse();
            encoder.FramesEncoded = 899;
            if (!Wedged()) throw new Exception("Non-key output hid a missing first keyframe");
            Set(encoder, "_lastKeyframeTicks", 0L);
            Set(engine, "_encodedStreamReady", true);
            Elapse();
            if (Wedged()) throw new Exception("Recovered first keyframe did not reset the deadline");
            Elapse();
            if (!Wedged()) throw new Exception("An established encoder may still stall");
            encoder.FramesEncoded++;
            if (Wedged()) throw new Exception("Progress did not reset the deadline");
            Set(encoder, "<Fps>k__BackingField", 60);
            var slow = (Queue<DateTime>)Get(engine, "_wdSlowWindows")!;
            slow.Enqueue(DateTime.UtcNow.AddMinutes(-2));
            slow.Enqueue(DateTime.UtcNow.AddSeconds(-10));
            for (int i = 0; i < 100; i++)
            {
                Set(engine, "_wdEncodedAt", DateTime.UtcNow.AddSeconds(-1));
                encoder.FramesEncoded++;
                int expected = Math.Min(2 + i, EncoderStallPolicy.SlowWindowsForStarvation);
                if (Wedged() || slow.Count != expected || slow.Peek() < DateTime.UtcNow.AddMinutes(-1))
                    throw new Exception("Slow streaming leaked expired watchdog timestamps or dropped a recent sample");
            }
        }
        finally
        {
            (Get(engine, "_wdOurGpu") as IDisposable)?.Dispose();
            (Get(engine, "_wdAllGraphics") as IDisposable)?.Dispose();
        }
    }

    private static void StartRollback()
    {
        using var gate = new ReaderWriterLockSlim();
        var engine = Engine(new PipelineSession(0), gate);
        var session = (PipelineSession)Call(engine, "BeginCaptureSession")!;
        var source = new SlowCapture();
        source.Finish.SetResult();
        session.Capture = source;
        Set(engine, "_pipelineOpen", true);
        if (!(bool)Call(engine, "IsWatchdogCurrent", session)!) throw new Exception("Active watchdog rejected");
        try { Call(engine, "BeginCaptureSession"); throw new Exception("A live pipeline was overwritten"); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        Call(engine, "RollbackFailedStart", new InvalidOperationException("Synthetic failure after Prepare"), true);
        if (source.DisposeCount != 1 || !session.IsEmpty || engine.State != EngineState.Recovering)
            throw new Exception("Partial startup cleanup did not release its source exactly once");
        var replacement = (PipelineSession)Call(engine, "BeginCaptureSession")!;
        Set(engine, "_pipelineOpen", true);
        if ((bool)Call(engine, "IsWatchdogCurrent", session)! ||
            !(bool)Call(engine, "IsWatchdogCurrent", replacement)!)
            throw new Exception("Watchdog could act on another generation");
        Call(engine, "CheckCaptureProgress", session, true);
        if (!ReferenceEquals(Get(engine, "_pipeline"), replacement))
            throw new Exception("Stale watchdog replaced active session");
    }

    private static void MftInputs()
    {
        foreach (bool busy in new[] { false, true })
        {
            using var encoder = new VideoEncoder();
            Set(encoder, "_running", true);
            int errors = 0;
            var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            encoder.Failed += reason => { Interlocked.Increment(ref errors); failure.TrySetResult(reason); };
            var input = typeof(VideoEncoder).GetMethod("HandleMftInputFailure", Private)!;
            int code = busy ? Vortice.MediaFoundation.ResultCode.Notaccepting.Code : unchecked((int)0x80004005);
            var refusal = new COMException("Synthetic input refusal", code);
            if (busy)
            {
                input.Invoke(encoder, [refusal]);
                input.Invoke(encoder, [refusal]);
                if (!(bool)Get(encoder, "_running")! || encoder.MftInputRejections != 2 || errors != 0)
                    throw new Exception("Isolated MFT input refusal aborted the pipeline");
            }
            input.Invoke(encoder, [refusal]);
            typeof(VideoEncoder).GetMethod("FailWorkerOnce", Private)!.Invoke(encoder, ["second"]);
            string reason = failure.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            if ((bool)Get(encoder, "_running")! || errors != 1 ||
                !reason.Contains("ProcessInput") || !reason.Contains($"{code:X8}"))
                throw new Exception("MFT did not report the first input failure exactly once");
        }
        Console.WriteLine("PASS: single-owner startup rollback, stale watchdog rejection and bounded MFT input refusals");
    }

    private static void CaptureRestart()
    {
        using var gate = new ReaderWriterLockSlim();
        var engine = Engine(new PipelineSession(2), gate);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(engine, "_saveTask", writer.Task);
        Set(engine, "_writerTasks", new HashSet<Task> { writer.Task });
        var restart = Task.Run(() => Call(engine, "StopLocked", PipelineStopIntent.CaptureRestart));
        try
        {
            if (!restart.Wait(TimeSpan.FromSeconds(2)) || writer.Task.IsCompleted)
                throw new Exception("Capture restart waited for a replay or detached writer");
        }
        finally
        {
            writer.SetResult();
            restart.GetAwaiter().GetResult();
        }
    }

    public static void LateStop(VideoEncoder encoder, Action tick)
    {
        using var gate = new ReaderWriterLockSlim();
        var capture = new SlowCapture();
        var pipeline = new PipelineSession(3) { Capture = capture, Encoder = encoder };
        var engine = Engine(pipeline, gate);
        int abandoned = AbandonedPipelines.Count;
        int depth = encoder.QueueDepth;
        long repeats = encoder.FramesDuplicated;
        try
        {
            Call(engine, "StopLocked", PipelineStopIntent.CaptureRestart);
            if ((bool)Get(encoder, "_running")! || capture.Disposed || AbandonedPipelines.Count != abandoned + 1)
                throw new Exception("Timed-out capture was destroyed too early or still encoding");
            tick();
            if (encoder.QueueDepth != depth || encoder.FramesDuplicated != repeats)
                throw new Exception("Abandoned encoder kept producing repeats");
        }
        finally { capture.Finish.TrySetResult(); }
        if (!SpinWait.SpinUntil(() => AbandonedPipelines.Count == abandoned, TimeSpan.FromSeconds(3)) ||
            !capture.Disposed || !pipeline.IsEmpty)
            throw new Exception("Late capture completion did not retire the old pipeline");
        Console.WriteLine("PASS: timed-out capture stopped encoding and released its pipeline on late completion");
    }

    private sealed class SlowCapture(bool deferred = false) : IScreenCapture
    {
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ID3D11Device D3DDevice => throw new NotSupportedException();
        public ID3D11DeviceContext D3DContext => throw new NotSupportedException();
        public int Width => 64;
        public int Height => 64;
        public long FramesReceived => 0;
        public long FramesAccepted => 0;
        public long InvalidCursorShapes => 0;
        public event Action<CapturedSurface>? FrameArrived { add { } remove { } }
        public event Action<CaptureFailure>? Failed { add { } remove { } }
        public void Prepare(int monitorIndex, int targetFps, bool captureCursor, long generation) => throw new NotSupportedException();
        public void Start() => throw new NotSupportedException();
        public bool StopCompleted { get; private set; }
        public int DisposeCount { get; private set; }
        public bool Disposed => DisposeCount != 0;
        public Task? PendingStop => deferred && !StopCompleted ? Finish.Task : null;
        public void Stop()
        {
            Stopping.TrySetResult();
            StopCompleted = deferred ? Finish.Task.IsCompletedSuccessfully : Finish.Task.Wait(TimeSpan.FromSeconds(15));
        }
        public void Dispose() => DisposeCount++;
    }

    private sealed class BrokenFence(bool wait) : ICaptureSlotFence
    {
        public int Waits, Releases;
        public readonly COMException Failure = new("Synthetic D3D device loss", unchecked((int)0x887A0005));
        public void WaitChildFence(long published)
        {
            Waits++;
            if (wait) throw Failure;
        }
        public void ReleaseSlot(int slot)
        {
            Releases++;
            throw Failure;
        }
    }

    private static void FenceFailure(bool wait)
    {
        RemoteCaptureFailureBudget.ResetForTests();
        try
        {
            using var source = new RemoteDesktopDuplicationSource(null);
            var fence = new BrokenFence(wait);
            int delivered = 0, failures = 0;
            CaptureFailure? report = null;
            source.FrameArrived += _ => delivered++;
            source.Failed += failure =>
            {
                failures++;
                report = failure;
                throw new InvalidOperationException("Synthetic failure observer");
            };
            for (int i = 0; i < 2; i++)
                if (source.DeliverSlot(fence, 0, 1, default)) throw new Exception("Broken slot was accepted");
            if (delivered != (wait ? 0 : 1) || failures != 1 || fence.Waits != 1 || fence.Releases != delivered ||
                report?.Kind != CaptureFailureKind.DeviceLost || report?.Error != fence.Failure ||
                source.FramesAccepted != 0 || RemoteCaptureFailureBudget.ConsecutiveFailures != 1)
                throw new Exception("DDA reused a failed slot or did not report device loss exactly once");
        }
        finally { RemoteCaptureFailureBudget.ResetForTests(); }
    }
}
