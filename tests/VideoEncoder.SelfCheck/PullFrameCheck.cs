using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using Aura.Core.Encoding;
using Aura.Core.Capture;
using Aura.Core.Capture.Host;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class PullFrameCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int Size = 64;
    private const long Origin = 100_000_000;

    public static void Run()
    {
        D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Warp, DeviceCreationFlags.BgraSupport,
            [Vortice.Direct3D.FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using (device)
        using (context)
        {
            RemoteRing(device!, context!);
            TextureMutexCheck.Run(device!, context!);
            foreach (int fps in new[] { 60, 144, 240 })
                foreach (int delayMs in new[] { 50, 100, 150 })
                    Check(device!, context!, fps, delayMs, slots: 64);
            Check(device!, context!, 60, 100, slots: 1);
            CheckFullQueue(device!, context!, pull: false);
            CheckFullQueue(device!, context!, pull: true);
        }
        Console.WriteLine("PASS: WARP pull CFR uses previous pixels during catch-up and after pool exhaustion");
        Console.WriteLine("PASS: WARP push/pull evict duplicates first, 500 replacements leave exactly three inputs");
        CheckPacerFailure();
    }

    private static void CheckFullQueue(ID3D11Device device, ID3D11DeviceContext context, bool pull)
    {
        const int fps = 60;
        using var source = device.CreateTexture2D(new Texture2DDescription
        {
            Width = Size, Height = Size, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new(1, 0)
        });
        using var encoder = new VideoEncoder();
        var pool = new EncoderTexturePool(device, Size, Size, maxSlots: 4);
        void Set(string key, object value) => typeof(VideoEncoder).GetField(key, Private)!.SetValue(encoder, value);
        Set("_device", device);
        Set("_copyPool", pool);
        Set("_maxInputQueue", 3);
        Set("_pullPacing", pull);
        Set("_running", true);
        typeof(VideoEncoder).GetProperty(nameof(VideoEncoder.Fps))!.SetValue(encoder, fps);
        var available = (SemaphoreSlim)typeof(VideoEncoder).GetField("_inputAvailable", Private)!.GetValue(encoder)!;
        var take = typeof(VideoEncoder).GetMethod("TakeInput", Private)!;
        long Time(int slot) => pull ? PullCfrPolicy.SlotPts(slot, Origin, fps) : EncoderCfrPolicy.SlotPts(slot, Origin, fps);
        void Submit(int slot)
        {
            encoder.SubmitFrame(source, Time(slot), context);
            if (pull) encoder.CloseDuePullSlots(Time(slot));
        }

        Submit(0);
        Submit(2);
        if (!encoder.InputQueueSaturated || encoder.ShouldDeferConversion)
            throw new Exception("A queued repeat incorrectly blocked conversion of a fresh frame");
        Submit(3);
        if (!encoder.ShouldDeferConversion)
            throw new Exception("A queue of real frames kept accepting conversions");
        if (encoder.QueueDepth != 3 || encoder.FramesDuplicated != 1 ||
            encoder.FramesDiscardedDuplicates != 1 || encoder.FramesDroppedRealQueue != 0)
            throw new Exception("A fresh frame failed to evict a repeat first");
        for (int i = 4; i <= 502; ++i) Submit(i);
        if (encoder.FramesDroppedRealQueue != 499 || encoder.FramesDroppedNoSlot != 0 ||
            available.CurrentCount != encoder.QueueDepth || encoder.QueueDepth != 3)
            throw new Exception($"After replacements, pull={pull}, queued={encoder.QueueDepth}, signals={available.CurrentCount}");
        for (int i = 500; i <= 502; ++i)
        {
            object?[] args = [0, null];
            if (!(bool)take.Invoke(encoder, args)!) throw new Exception($"Missed input {i}");
            object frame = args[1]!;
            if ((long)frame.GetType().GetProperty("Ticks")!.GetValue(frame)! != Time(i))
                throw new Exception($"Unexpected input at {i}");
            pool.Release((ID3D11Texture2D)frame.GetType().GetProperty("Texture")!.GetValue(frame)!);
        }
        if (available.CurrentCount != 0 || (bool)take.Invoke(encoder, [0, null])!)
            throw new Exception("Empty queue left work pending");
    }

    private static void CheckPacerFailure()
    {
        using var encoder = new VideoEncoder();
        var running = typeof(VideoEncoder).GetField("_running", Private)!;
        running.SetValue(encoder, true);
        typeof(VideoEncoder).GetProperty(nameof(VideoEncoder.Fps))!.SetValue(encoder, 60);
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        encoder.Failed += message => failure.TrySetResult(message);
        encoder.PreparePullFrame = () => throw new InvalidOperationException("synthetic pacer failure");
        var pacer = typeof(VideoEncoder).GetMethod("PacerLoop", Private)!;
        Task.Run(() => pacer.Invoke(encoder, null)).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        if ((bool)running.GetValue(encoder)! ||
            !failure.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult().Contains("synthetic pacer failure"))
            throw new Exception("A failed pacer left the encoder silently active");
        Console.WriteLine("PASS: pacer failure stops intake and requests recovery");
    }

    private static void RemoteRing(ID3D11Device device, ID3D11DeviceContext context)
    {
        using var v5 = device.QueryInterface<ID3D11Device5>();
        using var channel = CaptureHostChannel.Create(CaptureHostSessionNames.CreateSessionName());
        var control = channel.Control;
        // Модель приёмника без второго процесса. Все COM-объекты принадлежат фикстуре.
        var type = typeof(CaptureHostSession);
        using var session = (CaptureHostSession)Activator.CreateInstance(type, Private, null, [channel], null)!;
        type.GetProperty(nameof(session.Context4))!.SetValue(session, context.QueryInterface<ID3D11DeviceContext4>());
        type.GetProperty(nameof(session.ChildProcessId))!.SetValue(session, Environment.ProcessId);
        type.GetField("_childFence", Private)!.SetValue(session, v5.CreateFence(8, FenceFlags.None));
        type.GetField("_parentFence", Private)!.SetValue(session, v5.CreateFence(1, FenceFlags.None));
        var remote = new RemoteDesktopDuplicationSource(null);
        typeof(RemoteDesktopDuplicationSource).GetField("_session", Private)!.SetValue(remote, session);
        if (remote.HostProcessId != Environment.ProcessId) throw new Exception("DDA host PID unavailable to metrics");
        var read = typeof(RemoteDesktopDuplicationSource).GetMethod("TryProcessNextFrame", Private)!;
        bool Read() => (bool)read.Invoke(remote, null)!;
        for (long i = 1; i <= 8; i++)
        {
            int slot = (int)((i - 1) % CaptureHostProtocol.SlotCount);
            control.WriteSlotLong(slot, CaptureHostProtocol.SlotOffPublishedFence, i);
            if (Read()) throw new Exception("DDA consumed an unpublished slot");
            control.WriteSlotLong(slot, CaptureHostProtocol.SlotOffSequence, i);
            if (!Read() || Read() || remote.FramesReceived != i || remote.FramesAccepted != i)
                throw new Exception($"DDA delayed or repeated frame {i}");
        }
        Console.WriteLine("PASS: WARP DDA reads partially filled ring in publication order");
    }

    private static void Check(ID3D11Device device, ID3D11DeviceContext context, int fps, int delayMs, int slots)
    {
        var desc = new Texture2DDescription
        {
            Width = Size, Height = Size, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new(1, 0)
        };
        using var source = device.CreateTexture2D(desc);
        using var staging = device.CreateTexture2D(desc with
            { Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read });
        using var encoder = new VideoEncoder();
        var pool = new EncoderTexturePool(device, Size, Size, maxSlots: slots);
        void Set(string key, object value) => typeof(VideoEncoder).GetField(key, Private)!.SetValue(encoder, value);
        Set("_device", device);
        Set("_copyPool", pool);
        Set("_maxInputQueue", 64);
        Set("_running", true);
        typeof(VideoEncoder).GetProperty(nameof(VideoEncoder.Fps))!.SetValue(encoder, fps);

        long Time(int slot) => PullCfrPolicy.SlotPts(slot, Origin, fps);
        unsafe void Submit(int slot, byte level)
        {
            byte[] data = Enumerable.Repeat(level, Size * Size * 4).ToArray();
            fixed (byte* bytes = data) context.UpdateSubresource(source, 0, null, (IntPtr)bytes, Size * 4, 0);
            encoder.SubmitFrame(source, Time(slot), context);
        }
        byte Read(ID3D11Texture2D texture)
        {
            context.CopyResource(staging, texture);
            var map = context.Map(staging, 0, MapMode.Read);
            try { return Marshal.ReadByte(map.DataPointer); }
            finally { context.Unmap(staging, 0); }
        }

        Submit(0, 32);
        encoder.CloseDuePullSlots(Time(0));
        int next = (int)Math.Round(delayMs * fps / 1000d);
        Submit(next, 192);
        for (int i = 0; i < next; i++) encoder.CloseDuePullSlots(Time(next));
        if (slots == 1)
        {
            if (encoder.FramesDroppedNoSlot != 1 || Read(pool.Latest!) != 32)
                throw new Exception("A rejected frame changed the repeat source");
            return;
        }

        encoder.CloseDuePullSlots(Time(next + 1));
        int index = 0;
        var queue = (IEnumerable)typeof(VideoEncoder).GetField("_inputQueue", Private)!.GetValue(encoder)!;
        foreach (object frame in queue)
        {
            object Property(string key) => frame.GetType().GetProperty(key)!.GetValue(frame)!;
            byte pixel = Read((ID3D11Texture2D)Property("Texture"));
            if ((long)Property("Ticks") != Time(index) || (bool)Property("IsDuplicate") != (index != 0 && index != next) ||
                pixel != (index < next ? 32 : 192))
                throw new Exception($"Incorrect content in slot {index} at {fps} fps, pixel {pixel}");
            index++;
        }
        if (index != next + 2) throw new Exception($"Expected {next + 2} frames, got {index}");
        if (fps == 60 && delayMs == 100)
            RecoveryCheck.LateStop(encoder, () => encoder.CloseDuePullSlots(Time(next + 4)));
    }
}
