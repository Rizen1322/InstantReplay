using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace Aura.Core.Capture.Host;

/// <summary>Локальные дескрипторы одной стороны канала. Живут столько же, сколько читатель или издатель кадров.</summary>
internal sealed class CaptureHostChannel : IDisposable
{
    private readonly MemoryMappedFile _mapping;
    private int _disposed;
    public CaptureHostControl Control { get; }
    public EventWaitHandle Ready { get; }
    public EventWaitHandle Attach { get; }
    public EventWaitHandle Frame { get; }
    public EventWaitHandle Stop { get; }

    internal static CaptureHostChannel Create(string session) => new(session, true);
    internal static CaptureHostChannel Open(string session) => new(session, false);

    private CaptureHostChannel(string session, bool create)
    {
        string name = CaptureHostSessionNames.Mapping(session);
        _mapping = create ? MemoryMappedFile.CreateNew(name, CaptureHostProtocol.MappingBytes)
            : MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
        try
        {
            var view = _mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            try { Control = new CaptureHostControl(view); } // Control владеет отображением.
            catch { view.Dispose(); throw; }
            Ready = Connect(CaptureHostSessionNames.Ready(session));
            Attach = Connect(CaptureHostSessionNames.Attach(session));
            Frame = Connect(CaptureHostSessionNames.Frame(session));
            Stop = Connect(CaptureHostSessionNames.Stop(session));
        }
        catch
        {
            Dispose();
            throw;
        }

        EventWaitHandle Connect(string key) => create
            ? new EventWaitHandle(false, EventResetMode.AutoReset, key)
            : EventWaitHandle.OpenExisting(key);
    }

    public CaptureHostState State => (CaptureHostState)Control.ReadInt(CaptureHostProtocol.OffState);

    public void Initialize(string monitorIdentity, int targetFps, bool cursor, long generation)
    {
        Control.WriteInt(CaptureHostProtocol.OffMagic, CaptureHostProtocol.Magic);
        Control.WriteInt(CaptureHostProtocol.OffVersion, CaptureHostProtocol.Version);
        Control.WriteUtf16(CaptureHostProtocol.OffMonitorIdentity, CaptureHostProtocol.MonitorIdentityBytes, monitorIdentity);
        Control.WriteInt(CaptureHostProtocol.OffTargetFps, targetFps);
        Control.WriteInt(CaptureHostProtocol.OffCaptureCursor, cursor ? 1 : 0);
        Control.WriteLong(CaptureHostProtocol.OffGeneration, generation);
        Control.WriteInt(CaptureHostProtocol.OffParentPid, Environment.ProcessId);
        Control.WriteInt(CaptureHostProtocol.OffState, (int)CaptureHostState.Starting);
    }

    public void PublishAttachment(nint childHandle)
    {
        if (State != CaptureHostState.Ready)
            throw new InvalidOperationException($"Воркер уже не ждёт подключения ({State})");
        for (int i = 0; i < CaptureHostProtocol.SlotCount; i++)
            Control.WriteSlotLong(i, CaptureHostProtocol.SlotOffReleasedFence, 1);
        Control.WriteLong(CaptureHostProtocol.OffParentFenceChildHandle, childHandle);
        if (!Control.TryTransition(CaptureHostState.Ready, CaptureHostState.Running))
            throw new InvalidOperationException($"Воркер отменил подключение ({State})");
        Attach.Set();
    }

    public void MarkStopping()
    {
        // Запоздалое завершение в Aura не должно затереть причину отказа воркера.
        var state = State;
        while (state is CaptureHostState.Starting or CaptureHostState.Ready or CaptureHostState.Running)
        {
            if (Control.TryTransition(state, CaptureHostState.Stopping)) break;
            state = State;
        }
    }

    // Stop возможен и до Attach, например при отказе открытия общей текстуры в Aura.
    public bool WaitForAttachment(Process parent, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (Stop.WaitOne(0) || parent.HasExited) return false;
            var state = State;
            if (state == CaptureHostState.Running) return true;
            if (state is CaptureHostState.Stopping or CaptureHostState.Ended or CaptureHostState.Failed) return false;
            if (clock.Elapsed >= timeout) throw new TimeoutException("Aura не подключилась к воркеру");
            Attach.WaitOne(100);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop?.Dispose();
        Frame?.Dispose();
        Attach?.Dispose();
        Ready?.Dispose();
        Control?.Dispose();
        _mapping.Dispose();
    }
}
