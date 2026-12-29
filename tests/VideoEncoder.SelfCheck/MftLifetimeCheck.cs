using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aura.Core.Encoding;
using Vortice.MediaFoundation;

// Проверяем настоящую таблицу IMFAsyncCallback и передачу ссылки подставному
// IMFTrackedSample. MFStartup, видеокарта и захват экрана не нужны.
internal static unsafe class MftLifetimeCheck
{
    private static readonly FieldInfo Callback = typeof(MftTrackedSamples)
        .GetField("_callback", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly Func<nint, nint, long, long, IMFSample> Arm = typeof(MftTrackedSamples)
        .GetMethod("ArmSample", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<Func<nint, nint, long, long, IMFSample>>();

    private static uint AddRef(nint ptr) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)ptr)[1])(ptr);

    private static uint Release(nint ptr) =>
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)ptr)[2])(ptr);

    private static nint Address(MftTrackedSamples tracked) => (nint)Callback.GetValue(tracked)!;

    public static void Run()
    {
        for (int i = 0; i < 1024; i++)
        {
            using var tracked = new MftTrackedSamples();
            nint ptr = Address(tracked);
            var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)ptr)[0];
            Guid iid = Guid.Empty;
            nint result = 1;
            if (query(ptr, &iid, &result) >= 0 || result != 0)
                throw new Exception("MFT callback accepted an unsupported interface");
            iid = new("00000000-0000-0000-c000-000000000046");
            if (query(ptr, &iid, &result) != 0 || result != ptr || Release(result) != 1)
                throw new Exception("MFT IUnknown did not own exactly one reference");
            iid = new("a27003cf-2354-4f2a-8d6a-ab7cff15437e");
            if (query(ptr, &iid, &result) != 0 || result != ptr || AddRef(ptr) != 3)
                throw new Exception("MFT IMFAsyncCallback reference count is incorrect");
            tracked.Dispose();
            tracked.Dispose();
            if (Address(tracked) != 0 || Release(ptr) != 1 || Release(result) != 0)
                throw new Exception("MFT callback did not release its last external reference");
        }

        FailedAllocatorAndLateInvoke();
        nint pending = AbandonOwner();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (Release(pending) != 0)
            throw new Exception("An abandoned MFT owner was kept alive by its native callback");
        Console.WriteLine("PASS: 1024 MFT callback lifetimes, failed SetAllocator, late Invoke and final owner release");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint AbandonOwner()
    {
        var owner = new MftTrackedSamples();
        nint ptr = Address(owner);
        AddRef(ptr);
        GC.KeepAlive(owner);
        return ptr;
    }

    private struct Sample
    {
        public void** Vtable;
        public int References;
        public int AllocatorCalls;
        public int GetObjectCalls;
        public nint Callback;
    }

    private static void FailedAllocatorAndLateInvoke()
    {
        using var owner = new MftTrackedSamples();
        void** table = stackalloc void*[43];
        table[0] = (delegate* unmanaged[Stdcall]<Sample*, Guid*, nint*, int>)&QueryInterface;
        table[1] = (delegate* unmanaged[Stdcall]<Sample*, uint>)&RetainSample;
        table[2] = (delegate* unmanaged[Stdcall]<Sample*, uint>)&DropSample;
        table[3] = (delegate* unmanaged[Stdcall]<Sample*, nint, nint, int>)&SetAllocator;
        table[6] = (delegate* unmanaged[Stdcall]<Sample*, nint*, int>)&GetObject;
        table[36] = table[38] = (delegate* unmanaged[Stdcall]<Sample*, long, int>)&SetTime;
        var sample = new Sample { Vtable = table, References = 1 };
        nint raw = (nint)(&sample);
        try
        {
            using var broken = Arm(raw, Address(owner), 0, 1);
            throw new Exception("SetAllocator refusal went unnoticed");
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80004005)) { }
        if (sample.References != 1 || sample.Callback != 0)
            throw new Exception("A rejected MFT sample lost its original reference or leaked a duplicate");

        using (var submitted = Arm(raw, Address(owner), 1, 1))
        {
            if (sample.References != 1 || sample.Callback == 0 || sample.AllocatorCalls != 2)
                throw new Exception("A single allocator failure prevented a retry");
            owner.Dispose();
        }
        var invoke = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)sample.Callback)[4];
        if (sample.References != 0 || invoke(sample.Callback, raw) != 0 || sample.GetObjectCalls != 0 ||
            owner.CallbackError != null || Release(sample.Callback) != 0)
            throw new Exception("A late Invoke tried to return a sample into a closed MFT session");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterface(Sample* self, Guid* iid, nint* result)
    {
        self->References++;
        *result = (nint)self;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint RetainSample(Sample* self) => (uint)++self->References;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint DropSample(Sample* self) => (uint)--self->References;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetTime(Sample* self, long value) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetAllocator(Sample* self, nint callback, nint state)
    {
        if (++self->AllocatorCalls == 1) return unchecked((int)0x80004005);
        AddRef(callback);
        self->Callback = callback;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetObject(Sample* self, nint* result)
    {
        self->GetObjectCalls++;
        *result = 0;
        return unchecked((int)0x80004005);
    }
}
