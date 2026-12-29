using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Aura.Core.Encoding;
using Vortice.Direct3D11;
using Vortice.DXGI;
using SlotAction = Aura.Core.Encoding.RemoteNvencSession.SlotAction;

/// <summary>Настоящая копия WARP с управляемыми кодами возврата IDXGIKeyedMutex.</summary>
internal static unsafe class TextureMutexCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int Timeout = 0x102, Abandoned = 0x80;
    private const int DeviceRemoved = unchecked((int)0x887A0005);

    private struct Key
    {
        public void** Vtable;
        public int Capture, Repair, Release;
        public int Acquires, Releases;
    }

    internal static void Run(ID3D11Device device, ID3D11DeviceContext context)
    {
        RunHostReplies();
        var desc = new Texture2DDescription
        {
            Width = 64, Height = 64, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new(1, 0)
        };
        using var source = device.CreateTexture2D(desc);
        Check(0, 0, 0, null);
        Check(Timeout, Timeout, 0, null);
        Check(Timeout, Abandoned, 0, "WAIT_ABANDONED");
        Check(Abandoned, 0, 0, "WAIT_ABANDONED");
        Check(DeviceRemoved, 0, 0, "887A0005");
        Check(0, 0, DeviceRemoved, "ключ 1");
        Check(Timeout, 0, DeviceRemoved, "ключ 0");
        Console.WriteLine("PASS: WARP mutex timeout, failed repair, lost device, failed release and slot quarantine");

        void Check(int capture, int repair, int release, string? failure)
        {
            void** table = stackalloc void*[10];
            table[2] = (delegate* unmanaged[Stdcall]<Key*, int>)&Release;
            table[8] = (delegate* unmanaged[Stdcall]<Key*, ulong, uint, int>)&Acquire;
            table[9] = (delegate* unmanaged[Stdcall]<Key*, ulong, int>)&Unlock;
            Key key = new() { Vtable = table, Capture = capture, Repair = repair, Release = release };
            using var mutex = new IDXGIKeyedMutex((nint)(&key));
            using var dest = device.CreateTexture2D(desc);
            using var pool = new EncoderTexturePool(device, 64, 64, maxSlots: 1);
            var shared = typeof(EncoderTexturePool).GetField("_shared", Private)!;
            var slot = shared.FieldType.GetElementType()!;
            Array slots = Array.CreateInstance(slot, 1);
            slots.SetValue(Activator.CreateInstance(slot, [null, null, dest, mutex]), 0);
            shared.SetValue(pool, slots);
            var byAddress = (Dictionary<nint, int>)typeof(EncoderTexturePool).GetField("_slotOf", Private)!.GetValue(pool)!;
            byAddress.Add(dest.NativePointer, 0);
            var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pool.Corrupted += reason => reported.TrySetResult(reason);
            var frame = pool.TryCopy(source, context);
            if (failure is null)
            {
                if (capture == 0)
                {
                    if (frame != dest || key.Releases != 1) throw new Exception("Working mutex did not deliver the copy");
                    pool.Release(frame);
                    if (key.Releases != 2) throw new Exception("The discarded frame did not return its key");
                }
                else if (frame != null || key.Acquires != 2 || key.Releases != 0)
                    throw new Exception("Acquisition timeout copied pixels or skipped the recovery attempt");
                if (reported.Task.IsCompleted || pool.BusySlots != 0)
                    throw new Exception("Ordinary timeout leaked a slot or failed the pool");
                return;
            }

            string reason = reported.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            if (frame != null || !reason.Contains(failure) || pool.BusySlots != 1)
                throw new Exception($"Corrupt shared texture reused: {reason}");
            int calls = key.Acquires;
            pool.Release(dest);
            if (pool.TryCopy(source, context) != null || key.Acquires != calls || pool.BusySlots != 1)
                throw new Exception("A quarantined slot was acquired again");
        }
    }

    // Проверяем границу владения в родительском процессе без WARP и хоста.
    // Оба COM-объекта фиктивные, у текстуры вызывается только Release.
    internal static void RunHostReplies()
    {
        Check(1, 0, true, SlotAction.ReturnedKeyZero);
        Check(-NvencSession.StatusEncoderBusy, 0, true, SlotAction.ReturnedKeyZero);
        Check(RemoteNvencSession.EncodeSlotTimeout, Timeout, false, SlotAction.RecoverKeyOne);
        Check(RemoteNvencSession.EncodeNoInput, 0, false, SlotAction.RecoverKeyOne);
        Check(RemoteNvencSession.EncodeBadSlot, 0, false, SlotAction.Quarantine);
        Check(RemoteNvencSession.EncodeSlotAbandoned, Abandoned, false, SlotAction.Quarantine);
        Check(RemoteNvencSession.EncodeAcquireFailed, DeviceRemoved, false, SlotAction.Quarantine);
        Check(RemoteNvencSession.EncodeReleaseFailed, DeviceRemoved, false, SlotAction.Quarantine);
        Check(RemoteNvencSession.HostDead, 0, false, SlotAction.Quarantine);
        Check(1, 0, false, SlotAction.Quarantine); // отсутствующее подтверждение
        Check(RemoteNvencSession.EncodeSlotTimeout, DeviceRemoved, false, SlotAction.Quarantine);
        Console.WriteLine("PASS: NVENC host slot ownership, retry, timeout recovery, bad response and quarantine");

        static void Check(int code, int hr, bool returned, SlotAction expected)
        {
            var reply = RemoteNvencSession.DecodeEncode(code, hr, returned, retry: false);
            if (reply.Slot != expected || expected == SlotAction.Quarantine && reply.Result >= 0)
                throw new Exception($"Unsafe response for host status {code}, HRESULT 0x{hr:X8}");
            if (code is RemoteNvencSession.EncodeAcquireFailed or RemoteNvencSession.EncodeReleaseFailed &&
                !reply.FailureReason.Contains("887A0005"))
                throw new Exception("The host lost the actual mutex HRESULT");

            void** table = stackalloc void*[10];
            table[2] = (delegate* unmanaged[Stdcall]<Key*, int>)&Release;
            table[8] = (delegate* unmanaged[Stdcall]<Key*, ulong, uint, int>)&Acquire;
            table[9] = (delegate* unmanaged[Stdcall]<Key*, ulong, int>)&Unlock;
            Key key = new() { Vtable = table }, texture = new() { Vtable = table };
            using var mutex = new IDXGIKeyedMutex((nint)(&key));
            using var frame = new ID3D11Texture2D((nint)(&texture));
            using var pool = new EncoderTexturePool(null!, new EncoderSurfaceBudget(0, 0, 0, 0, 1, 1));
            var ledger = (PoolSlotLedger)typeof(EncoderTexturePool).GetField("_ledger", Private)!.GetValue(pool)!;
            var shared = typeof(EncoderTexturePool).GetField("_shared", Private)!;
            var slot = shared.FieldType.GetElementType()!;
            var entry = Activator.CreateInstance(slot, [null, null, frame, mutex])!;
            var written = slot.GetField("Written")!;
            written.SetValue(entry, true);
            Array slots = Array.CreateInstance(slot, 1);
            slots.SetValue(entry, 0);
            shared.SetValue(pool, slots);
            var byAddress = (Dictionary<nint, int>)typeof(EncoderTexturePool).GetField("_slotOf", Private)!.GetValue(pool)!;
            byAddress.Add(frame.NativePointer, 0);
            if (ledger.TryTake() != 0) throw new Exception("Test slot not available");

            pool.CompleteHostTransfer(frame, reply.Slot);
            if (expected == SlotAction.Quarantine)
            {
                pool.Release(frame);
                if (pool.BusySlots != 1 || key.Acquires != 0 || key.Releases != 0 || !(bool)written.GetValue(entry)!)
                    throw new Exception("Frame was offered for reuse before the failed host returned its key");
                return;
            }
            int calls = expected == SlotAction.RecoverKeyOne ? 1 : 0;
            if (pool.BusySlots != 0 || key.Acquires != calls || key.Releases != calls || (bool)written.GetValue(entry)!)
                throw new Exception("Incorrect parent-side mutex repair after host submission");
            if (code != -NvencSession.StatusEncoderBusy) return;
            if (ledger.TryTake() != 0) throw new Exception("Slot not returned after successful host copy");
            written.SetValue(entry, true);
            var retry = RemoteNvencSession.DecodeEncode(1, 0, false, retry: true);
            pool.CompleteHostTransfer(frame, retry.Slot);
            if (retry.Slot != SlotAction.Retry || pool.BusySlots != 1 || !(bool)written.GetValue(entry)! || key.Acquires != 0)
                throw new Exception("Busy retry released an unrelated frame in the same slot");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Acquire(Key* key, ulong value, uint timeout)
    {
        key->Acquires++;
        return value == 0 ? key->Capture : key->Repair;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Unlock(Key* key, ulong value)
    {
        key->Releases++;
        return key->Release;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Release(Key* key) => 0;
}
