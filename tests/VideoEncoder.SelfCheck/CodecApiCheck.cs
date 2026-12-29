using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aura.Core.Encoding;
using Vortice.MediaFoundation;

// Повторные инициализации без устройства. У IUnknown и ICodecAPI здесь один
// счётчик. Проверяем не только освобождение ссылки, но и ABI вызовов VARIANT.
internal static unsafe class CodecApiCheck
{
    private struct Fake
    {
        public void** Vtable;
        public int References;
        public uint Value;
        public ushort ValueType;
        public int Fail;
        public int Minimum;
        public uint Maximum;
        public uint ClampQuality;
    }

    private static readonly Guid Iid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    public static void Run()
    {
        void** table = stackalloc void*[10];
        table[0] = (delegate* unmanaged[Stdcall]<Fake*, Guid*, void**, int>)&QueryInterface;
        table[1] = (delegate* unmanaged[Stdcall]<Fake*, int>)&AddRef;
        table[2] = (delegate* unmanaged[Stdcall]<Fake*, int>)&Release;
        table[3] = (delegate* unmanaged[Stdcall]<Fake*, Guid*, int>)&Supported;
        table[5] = (delegate* unmanaged[Stdcall]<Fake*, Guid*, byte*, byte*, byte*, int>)&Range;
        table[8] = (delegate* unmanaged[Stdcall]<Fake*, Guid*, byte*, int>)&Read;
        table[9] = (delegate* unmanaged[Stdcall]<Fake*, Guid*, byte*, int>)&Write;
        Fake fake = new() { Vtable = table, References = 1 };
        using (var transform = new IMFTransform((IntPtr)(&fake)))
        {
            for (int i = 0; i < 32; ++i)
            {
                var api = CodecApi.For(transform) ?? throw new Exception("No test ICodecAPI");
                var key = CodecApiGuids.AVEncCommonQualityVsSpeed;
                if (fake.References != 2 || !api.IsSupported(key) ||
                    !api.TryGetUIntRange(key, out uint min, out uint max) || min != 1 || max != 75)
                    throw new Exception("Incorrect ownership or driver parameter range");
                api.Set(key, 51u);
                if (fake.ValueType != 19 || !api.TryReadUInt(key, out uint value) || value != 51)
                    throw new Exception("VT_UI4 round trip failed");
                api.Set(CodecApiGuids.AVLowLatencyMode, true);
                if (fake.ValueType != 11 || fake.Value != 65535)
                    throw new Exception("Low latency must be VARIANT_TRUE");
                if (i == 0) CheckAdaptation(api, &fake);
                fake.Fail = 1;
                if (api.IsSupported(key) || api.TryReadUInt(key, out _) ||
                    api.TryGetUIntRange(key, out _, out _) || api.SetDirect(key, 1, out _))
                    throw new Exception("A rejected setting was accepted");

                // Даже частично созданный VideoEncoder должен отдать свою ссылку.
                var encoder = new VideoEncoder();
                typeof(VideoEncoder).GetField("_codecApi", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(encoder, api);
                encoder.Dispose();
                encoder.Dispose();
                fake.Fail = 0;
                if (fake.References != 1 || api.SetDirect(key, 1, out _))
                    throw new Exception("ICodecAPI reference escaped Dispose");
            }
        }
        if (fake.References != 0) throw new Exception("Unbalanced COM lifetime");
        Console.WriteLine("PASS: 32 codec API sessions released without GC, VT_UI4 / VT_BOOL and failure status");
    }

    private static void CheckAdaptation(CodecApi api, Fake* fake)
    {
        var adapter = new QualityAdapter(api, 60, lowLatencyOn: true);
        for (int i = 1; i <= 12; ++i)
            adapter.Tick(i * 5000, 300 * i, 0, 0, 0, 0);
        adapter.Tick(65000, 3690, 90, 50, 0, 1);
        if (adapter.Preset != 75 || !adapter.LowLatency)
            throw new Exception("Static or slow input changed MFT quality or latency mode");
        adapter.Tick(70000, 3840, 240, 150, 0, 151);
        if (adapter.Preset != 56)
            throw new Exception("MFT missed 150 deferred frames at 30 of 60 fps");
        for (int i = 1; i <= 6; ++i)
            adapter.Tick(70000 + 5000 * i, 3840 + 300 * i, 240 + 300 * i, 150, 0, 151);
        if (adapter.Preset != 75) throw new Exception("MFT did not recover after six healthy windows");
        fake->Minimum = 80;
        fake->Maximum = 100;
        adapter = new QualityAdapter(api, 60, lowLatencyOn: true);
        adapter.Tick(5000, 150, 150, 20, 0, 150);
        if (adapter.Preset != 80 || fake->Value != 80) throw new Exception("MFT wrote below the reported minimum");
        fake->Minimum = 0;
        fake->Maximum = 0;
        adapter = new QualityAdapter(api, 60, lowLatencyOn: true);
        fake->ClampQuality = 63;
        adapter.Tick(10000, 300, 300, 0, 0, 300);
        if (adapter.Preset != 63) throw new Exception("MFT reported the requested preset instead of the accepted one");
        fake->ClampQuality = 0;
        Console.WriteLine("PASS: MFT static input, slow capture, saturated queue, recovery and driver limits");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterface(Fake* obj, Guid* iid, void** result)
    {
        *result = null;
        if (*iid != Iid) return unchecked((int)0x80004002);
        *result = obj;
        ++obj->References;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int AddRef(Fake* obj) => ++obj->References;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Release(Fake* obj) => --obj->References;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Supported(Fake* obj, Guid* key) => obj->Fail;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Range(Fake* obj, Guid* key, byte* min, byte* max, byte* step)
    {
        *(ushort*)min = 3;  // VT_I4
        *(int*)(min + 8) = obj->Minimum == 0 ? 1 : obj->Minimum;
        *(ushort*)max = 19; // VT_UI4
        *(uint*)(max + 8) = obj->Maximum == 0 ? 75u : obj->Maximum;
        return -obj->Fail;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Read(Fake* obj, Guid* key, byte* variant)
    {
        *(ushort*)variant = obj->ValueType;
        *(uint*)(variant + 8) = obj->Value;
        return -obj->Fail;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Write(Fake* obj, Guid* key, byte* variant)
    {
        obj->ValueType = *(ushort*)variant;
        obj->Value = obj->ValueType == 11 ? *(ushort*)(variant + 8) : *(uint*)(variant + 8);
        if (obj->ClampQuality > 0 && *key == CodecApiGuids.AVEncCommonQualityVsSpeed) obj->Value = obj->ClampQuality;
        return -obj->Fail;
    }
}
