using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aura.Core.Capture;
using Aura.Core.Interop;
using Vortice.DXGI;

/// <summary>Синтетический IDXGIOutputDuplication. Экран и D3D-устройство не открываются.</summary>
internal static unsafe class DesktopFrameReleaseCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int Removed = unchecked((int)0x887A0005), MissingTexture = unchecked((int)0x80004002);

    private struct Resource
    {
        public void** Vtable;
        public int Queries, Releases;
    }

    private struct Duplication
    {
        public void** Vtable;
        public Resource* Frame;
        public int Acquires, Releases, Returned;
    }

    public static void Run()
    {
        Check(prime: true, failQuery: false);
        Check(prime: false, failQuery: false);
        Check(prime: false, failQuery: true);
        Console.WriteLine("PASS: DDA checks ReleaseFrame HRESULT, returns both objects, preserves first processing failure");
    }

    private static void Check(bool prime, bool failQuery)
    {
        void** table = stackalloc void*[15];
        table[2] = (delegate* unmanaged[Stdcall]<Duplication*, int>)&Release;
        table[8] = (delegate* unmanaged[Stdcall]<Duplication*, uint, OutduplFrameInfo*, Resource**, int>)&Acquire;
        table[14] = (delegate* unmanaged[Stdcall]<Duplication*, int>)&ReleaseFrame;
        void** frameTable = stackalloc void*[3];
        frameTable[0] = (delegate* unmanaged[Stdcall]<Resource*, Guid*, nint*, int>)&Query;
        frameTable[2] = (delegate* unmanaged[Stdcall]<Resource*, int>)&ReleaseResource;
        Resource resource = new() { Vtable = frameTable };
        Duplication dup = new() { Vtable = table, Frame = failQuery ? &resource : null };
        using var source = new DesktopDuplicationSource("Synthetic");
        using var timer = new PreciseTimer();
        var type = typeof(DesktopDuplicationSource);
        var wrapper = new IDXGIOutputDuplication((nint)(&dup));
        type.GetField("_duplication", Private)!.SetValue(source, wrapper);
        type.GetField("_targetFps", Private)!.SetValue(source, 60);
        var token = Activator.CreateInstance(type.GetNestedType("RunToken", BindingFlags.NonPublic)!)!;
        try
        {
            if (prime) type.GetMethod("DiscardStaleFirstFrame", Private)!.Invoke(source, [wrapper]);
            else type.GetMethod("CaptureNextFrame", Private)!.Invoke(source, [token, timer]);
            throw new Exception("DDA ignored a failing release");
        }
        catch (TargetInvocationException ex)
        {
            int code = ex.InnerException is SharpGen.Runtime.SharpGenException sharp
                ? sharp.ResultCode.Code : ex.InnerException!.HResult;
            if (code != (failQuery ? MissingTexture : Removed)) throw;
        }

        source.Stop();
        if (dup.Acquires != 1 || dup.Returned != 1 || dup.Releases != 1 ||
            (failQuery && (resource.Releases != 1 || resource.Queries != 1)))
            throw new Exception("Unbalanced DDA resource release");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Acquire(Duplication* self, uint timeout, OutduplFrameInfo* info, Resource** frame)
    {
        self->Acquires++;
        info->AccumulatedFrames = 1;
        *frame = self->Frame;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ReleaseFrame(Duplication* self)
    {
        self->Returned++;
        return Removed;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Release(Duplication* self)
    {
        self->Releases++;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Query(Resource* self, Guid* iid, nint* value)
    {
        self->Queries++;
        *value = 0;
        return MissingTexture;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ReleaseResource(Resource* self)
    {
        self->Releases++;
        return 0;
    }
}
