using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace Aura.Core.Encoding;

/// <summary>
/// Входные кадры MFT, которые сами сообщают, когда энкодер их отпустил
/// (IMFTrackedSample, mfidl.h).
///
/// ЗАЧЕМ. Раньше слот пула под входным кадром освобождался, когда из MFT выходил
/// очередной сжатый кадр: «вышел один — значит, отпустил самый старый вход». Это
/// не договор Media Foundation: энкодер вправе держать входной кадр дольше
/// (просмотр вперёд, B-кадры, своя очередь), и тогда пул переписал бы пиксели
/// кадра, который MFT ещё читает. MFT становится рабочим путём именно тогда,
/// когда NVENC отказал, — то есть в самый неудачный момент.
///
/// Теперь каждый слот пула получает свой отслеживаемый образец (sample) с
/// текстурой слота. Перед подачей ему ставится владелец (SetAllocator): образец
/// держит на себе лишнюю ссылку и, когда её отпустят все остальные — и мы, и MFT,
/// — вызывает наш <see cref="Released"/>. Только тогда слот возвращается в пул.
/// Образцы переиспользуются, как и задумано у Microsoft для пулов образцов.
///
/// Vortice не описывает IMFTrackedSample, поэтому здесь прямые вызовы по vtable.
/// </summary>
internal sealed unsafe class MftTrackedSamples : IDisposable
{
    // IUnknown: 0 QueryInterface, 1 AddRef, 2 Release
    // IMFTrackedSample: 3 SetAllocator
    // IMFSample = IMFAttributes (3 + 30) + …: 36 SetSampleTime, 38 SetSampleDuration, 42 AddBuffer
    // IMFAsyncResult: 6 GetObject
    private const int VtSetAllocator = 3, VtSetSampleTime = 36, VtSetSampleDuration = 38, VtAddBuffer = 42;
    private const int VtResultGetObject = 6;

    private static readonly Guid IidSample = new("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4");
    private static readonly Guid IidTrackedSample = new("245bf8e9-0755-40f7-88a5-ae0f18d55e17");
    private static readonly Guid IidUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidAsyncCallback = new("a27003cf-2354-4f2a-8d6a-ab7cff15437e");

    /// <summary>MFT отпустил входной кадр с этой текстурой: её слот можно переписывать.</summary>
    public event Action<ID3D11Texture2D>? Released;
    internal event Action<Exception>? CallbackFailed;
    private Exception? _callbackError;
    internal Exception? CallbackError => Volatile.Read(ref _callbackError);

    /// <summary>Сколько раз MFT вернул образец (для лога при закрытии).</summary>
    public long ReleasedCount => Interlocked.Read(ref _releasedCount);
    private long _releasedCount;

    /// <summary>Сколько образцов заведено (по числу слотов, через которые прошли кадры).</summary>
    public int SampleCount { get { lock (_sync) return _byTexture.Count; } }

    private sealed class Entry(IntPtr sample, IntPtr identity, ID3D11Texture2D texture)
    {
        public IntPtr Sample = sample;          // наша ссылка, пока образец не в MFT
        public readonly IntPtr Identity = identity;
        public readonly ID3D11Texture2D Texture = texture;
        public bool InFlight;
    }

    private readonly object _sync = new();
    private readonly Dictionary<IntPtr, Entry> _byTexture = [];
    private readonly Dictionary<IntPtr, Entry> _byIdentity = [];
    private IntPtr _callback;
    private bool _disposed;

    public MftTrackedSamples()
    {
        var obj = (CallbackObject*)NativeMemory.Alloc((nuint)sizeof(CallbackObject));
        try
        {
            obj->Vtable = CallbackVtable;
            obj->References = 1;   // ссылка до Dispose, остальные принадлежат Media Foundation
            obj->Owner = GCHandle.ToIntPtr(GCHandle.Alloc(this, GCHandleType.Weak));
            _callback = (IntPtr)obj;
        }
        catch
        {
            NativeMemory.Free(obj);
            throw;
        }
    }

    /// <summary>
    /// Подать кадр: образец слота с временем и владельцем. Возвращает обёртку для
    /// ProcessInput; её нужно отпустить (Dispose) сразу после вызова, удачного или нет.
    /// Если MFT кадр не взял, обработчик сработает при этом же Dispose и вернёт слот.
    /// </summary>
    public IMFSample Prepare(ID3D11Texture2D texture, long time, long duration)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_byTexture.TryGetValue(texture.NativePointer, out var entry))
            {
                entry = Create(texture);
                _byTexture[texture.NativePointer] = entry;
                _byIdentity[entry.Identity] = entry;
            }
            if (entry.InFlight) throw new InvalidOperationException("образец слота ещё в энкодере");

            // Сохраняем обе наши ссылки (sample и callback) до успешного SetAllocator.
            // Ошибка не переводит слот в полёт, Dispose не может обогнать регистрацию.
            var wrapper = ArmSample(entry.Sample, _callback, time, duration);
            entry.InFlight = true;
            entry.Sample = IntPtr.Zero;
            return wrapper;
        }
    }

    private static IMFSample ArmSample(IntPtr sample, IntPtr callback, long time, long duration)
    {
        Check(Call<long>(sample, VtSetSampleTime, time));
        Check(Call<long>(sample, VtSetSampleDuration, duration));

        IntPtr tracked;
        Guid iid = IidTrackedSample;
        Check(QueryInterface(sample, &iid, &tracked));
        try
        {
            // Обёртка получает собственную ссылку до регистрации: после неё не
            // должно оставаться выделений памяти, способных сорвать передачу.
            var wrapper = new IMFSample(sample);
            Marshal.AddRef(sample);
            try
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Vtable(tracked)[VtSetAllocator])
                    (tracked, callback, IntPtr.Zero));
            }
            catch
            {
                wrapper.Dispose();
                throw;
            }
            Marshal.Release(sample);
            return wrapper;
        }
        finally { Marshal.Release(tracked); }
    }

    private static Entry Create(ID3D11Texture2D texture)
    {
        Check(MFCreateTrackedSample(out IntPtr tracked));
        IntPtr sample, identity;
        Guid iid = IidSample, unknown = IidUnknown;
        try { Check(QueryInterface(tracked, &iid, &sample)); }
        finally { Marshal.Release(tracked); }

        try
        {
            Check(QueryInterface(sample, &unknown, &identity));
            Marshal.Release(identity); // Только как ключ. Объект жив, пока жив образец.
            using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, 0, false);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtable(sample)[VtAddBuffer])(sample, buffer.NativePointer));
            return new Entry(sample, identity, texture);
        }
        catch
        {
            Marshal.Release(sample);
            throw;
        }
    }

    /// <summary>Образец вернулся от MFT (обработчик владельца).</summary>
    private void OnInvoke(IntPtr asyncResult)
    {
        if (Volatile.Read(ref _disposed)) return;
        IntPtr obj;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtable(asyncResult)[VtResultGetObject])(asyncResult, &obj));
        if (obj == IntPtr.Zero) throw new InvalidOperationException("MFT вернул пустой объект входного образца");
        Entry entry;
        try
        {
            IntPtr identity;
            Guid unknown = IidUnknown;
            Check(QueryInterface(obj, &unknown, &identity));
            Marshal.Release(identity);
            lock (_sync)
            {
                if (_disposed) return;
                if (!_byIdentity.TryGetValue(identity, out entry!) || !entry.InFlight)
                    throw new InvalidOperationException("MFT вернул неизвестный или уже освобождённый образец");

                // Возвращаем слот только вместе с действительной ссылкой на IMFSample.
                IntPtr keep;
                Guid iid = IidSample;
                Check(QueryInterface(obj, &iid, &keep));
                if (keep == IntPtr.Zero) throw new InvalidOperationException("MFT не вернул IMFSample");
                entry.Sample = keep;
                entry.InFlight = false;
            }
        }
        finally { Marshal.Release(obj); }
        Interlocked.Increment(ref _releasedCount);
        if (!Volatile.Read(ref _disposed)) Released?.Invoke(entry.Texture);
    }

    public void Dispose()
    {
        DisposeCore();
        GC.SuppressFinalize(this);
    }

    ~MftTrackedSamples()
    {
        if (_callback != IntPtr.Zero) DisposeCore();
    }

    private void DisposeCore()
    {
        lock (_sync)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
            Released = null;
            CallbackFailed = null;
        }
        // Новые Prepare и возвраты больше не меняют словари. Освобождаем без
        // блокировки: последняя ссылка на образец может инициировать Invoke.
        try
        {
            foreach (var entry in _byTexture.Values)
                if (entry.Sample != IntPtr.Zero) Marshal.Release(entry.Sample);
            lock (_sync)
            {
                _byTexture.Clear();
                _byIdentity.Clear();
            }
        }
        finally
        {
            IntPtr callback = Interlocked.Exchange(ref _callback, IntPtr.Zero);
            if (callback != IntPtr.Zero) ReleaseCallback(callback);
        }
    }

    // ---------------- обработчик IMFAsyncCallback ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackObject
    {
        public IntPtr* Vtable;
        public IntPtr Owner;   // GCHandle (Weak) на MftTrackedSamples
        public int References;
    }

    private static readonly IntPtr* CallbackVtable = CreateVtable();

    private static IntPtr* CreateVtable()
    {
        var vtable = (IntPtr*)NativeMemory.Alloc(5, (nuint)IntPtr.Size);
        vtable[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&CbQueryInterface;
        vtable[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&CbAddRef;
        vtable[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&CbRelease;
        vtable[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, uint*, int>)&CbGetParameters;
        vtable[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&CbInvoke;
        return vtable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CbQueryInterface(IntPtr self, Guid* iid, IntPtr* result)
    {
        if (result == null) return unchecked((int)0x80004003); // E_POINTER
        *result = IntPtr.Zero;
        if (iid == null) return unchecked((int)0x80004003);
        if (*iid == IidUnknown || *iid == IidAsyncCallback)
        {
            RetainCallback(self);
            *result = self;
            return 0;
        }
        return unchecked((int)0x80004002);   // E_NOINTERFACE
    }

    // У позднего Invoke держателем ссылки остаётся MF. Слабый GCHandle не
    // удерживает сессию, но сам дескриптор нужен до последнего COM Release.
    private static uint RetainCallback(IntPtr self) =>
        (uint)Interlocked.Increment(ref ((CallbackObject*)self)->References);

    private static uint ReleaseCallback(IntPtr self)
    {
        var obj = (CallbackObject*)self;
        int remaining = Interlocked.Decrement(ref obj->References);
        if (remaining == 0)
        {
            GCHandle.FromIntPtr(obj->Owner).Free();
            NativeMemory.Free(obj);
        }
        return (uint)remaining;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint CbAddRef(IntPtr self) => RetainCallback(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint CbRelease(IntPtr self) => ReleaseCallback(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CbGetParameters(IntPtr self, uint* flags, uint* queue) => unchecked((int)0x80004001); // E_NOTIMPL

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CbInvoke(IntPtr self, IntPtr asyncResult)
    {
        MftTrackedSamples? owner = null;
        try
        {
            var handle = GCHandle.FromIntPtr(((CallbackObject*)self)->Owner);
            owner = handle.Target as MftTrackedSamples;
            owner?.OnInvoke(asyncResult);
        }
        catch (Exception ex)
        {
            // Исключения нельзя пропускать через границу IMFAsyncCallback.
            // Ошибку возврата образца передаём конвейеру один раз.
            if (owner is not null && Interlocked.CompareExchange(ref owner._callbackError, ex, null) is null)
            {
                try { owner.CallbackFailed?.Invoke(ex); }
                catch (Exception handlerError) { Volatile.Write(ref owner._callbackError, handlerError); }
            }
        }
        return 0;
    }

    // ---------------- вызовы по vtable ----------------

    private static IntPtr* Vtable(IntPtr obj) => *(IntPtr**)obj;

    private static int QueryInterface(IntPtr obj, Guid* iid, IntPtr* result) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vtable(obj)[0])(obj, iid, result);

    private static int Call<T>(IntPtr obj, int slot, T value) where T : unmanaged =>
        ((delegate* unmanaged[Stdcall]<IntPtr, T, int>)Vtable(obj)[slot])(obj, value);

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateTrackedSample(out IntPtr trackedSample);
}
