using System.Reflection;
using Aura.Core.Engine;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static class DdaLifetimeCheck
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    // A hosted runner has no physical output to duplicate. Stop must preserve
    // the real WARP device and context and keep both output references until
    // the worker exits. The null-handle wrappers never receive DXGI calls.
    private static void PrepareSoftwareDevice(IDisposable capture)
    {
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out ID3D11Device device, out _, out ID3D11DeviceContext context).CheckError();
        void Set(string name, object value) => capture.GetType().GetField(name, Private)!.SetValue(capture, value);
        Set("_device", device);
        Set("_context", context);
        Set("_monitorIdentity", "test-warp-" + Guid.NewGuid().ToString("N"));
        Set("_generation", 1L);
        Set("_output", new IDXGIOutput1(IntPtr.Zero));
        Set("_duplication", new IDXGIOutputDuplication(IntPtr.Zero));
        Set("_prepared", true);
    }

    internal static void CheckLifetime(bool software)
    {
        var type = typeof(ReplayEngine).Assembly.GetType("Aura.Core.Capture.DesktopDuplicationSource")!;
        using var capture = (IDisposable)Activator.CreateInstance(type)!;
        if (software) PrepareSoftwareDevice(capture);
        else type.GetMethod("Prepare")!.Invoke(capture, [0, 30, false, 1L]);
        string[] fields = ["_device", "_context", "_output", "_duplication"];
        var resources = fields.Select(name => type.GetField(name, Private)!.GetValue(capture)).ToArray();
        if (resources.Any(r => r is null)) throw new Exception("DDA lifetime fixture has missing resources");
        var device = (ID3D11Device)resources[0]!;
        var context = (ID3D11DeviceContext)resources[1]!;
        using var release = new ManualResetEventSlim();
        var thread = new Thread(() => release.Wait()) { IsBackground = true };
        thread.Start();
        type.GetField("_thread", Private)!.SetValue(capture, thread);
        try
        {
            type.GetMethod("Stop")!.Invoke(capture, null);
            if ((bool)type.GetProperty("StopCompleted")!.GetValue(capture)!)
                throw new Exception("Unstopped DDA reported a completed stop");

            // Незавершившаяся остановка обязана пометить выход занятым: без этого
            // следующая попытка снова дёрнула бы нативный DuplicateOutput и
            // получила E_INVALIDARG — ровно та петля, от которой защищает этап.
            var heldRegistry = type.Assembly.GetType("Aura.Core.Capture.HeldCaptureOutputs")!;
            var identity = (string)type.GetField("_monitorIdentity", Private)!.GetValue(capture)!;
            if (!(bool)heldRegistry.GetMethod("IsHeld", BindingFlags.Public | BindingFlags.Static |
                                                        BindingFlags.NonPublic, [typeof(string)])!
                    .Invoke(null, [identity])!)
                throw new Exception("Hung DDA stop did not mark its output as held");

            type.GetMethod("Stop")!.Invoke(capture, null);
            capture.Dispose();
            for (int i = 0; i < fields.Length; i++)
                if (!ReferenceEquals(resources[i], type.GetField(fields[i], Private)!.GetValue(capture)))
                    throw new Exception("Hung DDA lost ownership of " + fields[i]);
            if (device.NativePointer == IntPtr.Zero || context.NativePointer == IntPtr.Zero)
                throw new Exception("Hung DDA released its device or context");
            try
            {
                type.GetMethod("Prepare")!.Invoke(capture, [0, 30, false, 2L]);
                throw new Exception("Hung DDA allowed Prepare to overwrite its resources");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        }
        finally
        {
            type.GetField("_threadStuck", Private)!.SetValue(capture, false);
            var heldRegistry = type.Assembly.GetType("Aura.Core.Capture.HeldCaptureOutputs")!;
            heldRegistry.GetMethod("ResetForTests", BindingFlags.Public | BindingFlags.Static |
                                                    BindingFlags.NonPublic)!.Invoke(null, null);
            release.Set();
            thread.Join();
        }
        capture.Dispose();
        if (device.NativePointer != IntPtr.Zero || context.NativePointer != IntPtr.Zero ||
            fields.Any(name => type.GetField(name, Private)!.GetValue(capture) != null))
            throw new Exception("Completed DDA stop did not release its resources");
        Console.WriteLine($"PASS: {(software ? "WARP" : "hardware")} DDA holds resources during timeout, " +
                          "rejects reuse, marks its output and cleans up after completion");
    }

}
