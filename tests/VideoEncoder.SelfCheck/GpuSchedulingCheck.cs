using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Hardware;
using Aura.Core.Interop;

internal static class GpuSchedulingCheck
{
    private const long First = unchecked((long)0xFFF13210_F0000007);
    private const long Second = 0x11223344_F0000007;

    public static void Run()
    {
        CheckLoadAcrossAdapters();
        CheckDeferredWindow();
        if (Marshal.SizeOf<GpuScheduling.AdapterInfo>() != 20)
            throw new Exception("D3DKMT_ADAPTERINFO no longer matches the Windows SDK");

        var opened = new[] { Adapter(1, First), Adapter(2, Second) };
        var closed = new List<uint>();
        var asked = new List<uint>();
        int Enumerate(Span<GpuScheduling.AdapterInfo> target)
        {
            if (!target.IsEmpty) opened.CopyTo(target);
            return opened.Length;
        }

        bool? Probe(long? luid, bool? first, bool? second)
        {
            closed.Clear();
            asked.Clear();
            var value = GpuScheduling.HagsEnabled(luid, Enumerate, handle =>
            {
                asked.Add(handle);
                return handle == 1 ? first : second;
            }, closed.Add);
            if (!closed.SequenceEqual([1u, 2u]))
                throw new Exception("HAGS query leaked an enumerated adapter or closed a handle twice");
            return value;
        }

        if (Probe(null, null, null) != null || Probe(null, false, null) != null ||
            Probe(null, false, false) != false || Probe(null, true, null) != true ||
            Probe(null, null, true) != true || Probe(123, false, false) != null || asked.Count != 0)
            throw new Exception("Unknown HAGS state was treated as disabled or an absent LUID was ignored");
        if (Probe(First, true, false) != true || !asked.SequenceEqual([1u]) ||
            Probe(Second, true, false) != false || !asked.SequenceEqual([2u]))
            throw new Exception("GPU scheduling used a different adapter with identical LUID low bits");

        int high = NativeMethods.D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH;
        int realtime = NativeMethods.D3DKMT_SCHEDULINGPRIORITYCLASS_REALTIME;
        if (VideoEncoder.HostGpuPriority(Probe(First, null, false)) != high ||
            VideoEncoder.HostGpuPriority(Probe(First, false, true)) != realtime ||
            VideoEncoder.HostGpuPriority(Probe(First, true, false)) != high)
            throw new Exception("NVENC priority reused a prior adapter query after device recreation");

        closed.Clear();
        if (GpuScheduling.HagsEnabled(null, Enumerate, _ => throw new InvalidOperationException("test"), handle =>
        {
            closed.Add(handle);
            if (handle == 1) throw new InvalidOperationException("test");
        }) != null || !closed.SequenceEqual([1u, 2u]))
            throw new Exception("An exceptional HAGS query leaked a later adapter");

        closed.Clear();
        if (GpuScheduling.HagsEnabled(null, adapters =>
        {
            if (adapters.IsEmpty) return 2;
            adapters[0] = opened[0];
            return -1;
        }, _ => true, closed.Add) != null || !closed.SequenceEqual([1u]))
            throw new Exception("Partial enumeration leaked a handle or was treated as a successful probe");
        if (GpuScheduling.HagsEnabled(null, _ => 0, _ => true, closed.Add) != null)
            throw new Exception("An empty adapter list reported a known HAGS state");
        Console.WriteLine("PASS: HAGS unknown, mixed GPUs, selected LUID, failed queries, adapter cleanup and changing host priority");
    }

    private static void CheckLoadAcrossAdapters()
    {
        const nint graphics = 1, encode = 2;
        var readings = new Dictionary<nint, Dictionary<string, double>>
        {
            [graphics] = new() { [GpuEngineReading.AdapterName(First) + "0"] = 95,
                                 [GpuEngineReading.AdapterName(Second) + "0"] = 5 },
            [encode] = new() { [GpuEngineReading.AdapterName(First) + "0"] = 3,
                               [GpuEngineReading.AdapterName(Second) + "0"] = 88 }
        };
        (double Graphics, double Encode)? Sample(long? adapter) =>
            GpuEngineLoad.ReadPair(adapter, graphics, encode, (counter, luid) =>
                readings.TryGetValue(counter, out var values)
                    ? GpuEngineReading.From(values, luid) : GpuEngineReading.Error);

        if (Sample(First) != (95d, 3d) || Sample(Second) != (5d, 88d) || Sample(null) != null ||
            Sample(0) != null || Sample(First) != (95d, 3d))
            throw new Exception("Minute GPU statistics reused a previous LUID or selected a system-wide peak");
        readings[graphics].Remove(GpuEngineReading.AdapterName(First) + "0");
        if (Sample(First) != null || Sample(Second) != (5d, 88d))
            throw new Exception("A disappeared GPU was reported as idle or replaced with another GPU");
        readings.Remove(encode);
        if (Sample(Second) != null)
            throw new Exception("Failed encode counter reported normal load");
        Console.WriteLine("PASS: minute GPU load follows the encoder LUID across switches, missing adapters and counter failure");
    }

    private static void CheckDeferredWindow()
    {
        // Старт следующей сессии пропустил инициализацию под занятым
        // _statsSync. Не стартуем движок, таймер, PDH или видеоустройство.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var engine = (ReplayEngine)RuntimeHelpers.GetUninitializedObject(typeof(ReplayEngine));
        using var encoder = new VideoEncoder();
        var next = new PipelineSession(2) { Encoder = encoder };
        FieldInfo Field(string name) => typeof(ReplayEngine).GetField(name, flags)!;
        Field("_statsSync").SetValue(engine, new object());
        Field("_pipeline").SetValue(engine, next);
        Field("_lastNoSlot").SetValue(engine, 44L);
        Field("_lastLate").SetValue(engine, 99L);
        var dump = typeof(ReplayEngine).GetMethod("DumpStats", flags)!;
        dump.Invoke(engine, ["stale", new PipelineSession(1)]);
        if (Field("_statsOwner").GetValue(engine) is not null)
            throw new Exception("Retired timer started a window on a new pipeline");
        dump.Invoke(engine, ["current", next]);
        if (!Equals(Field("_statsOwner").GetValue(engine), (2L, (long?)null)) ||
            !Equals(Field("_statsWindowStart").GetValue(engine), next.StartedUtc) ||
            !Equals(Field("_lastNoSlot").GetValue(engine), 0L) || !Equals(Field("_lastLate").GetValue(engine), 0L))
            throw new Exception("Delayed stats reset counted stale drops or compressed two minutes into one");
        Console.WriteLine("PASS: stale GPU timer ignored and delayed statistics retain the current session duration");
    }

    private static GpuScheduling.AdapterInfo Adapter(uint handle, long luid) =>
        new() { Handle = handle, Low = unchecked((uint)luid), High = (int)(luid >> 32) };
}
