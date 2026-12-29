using System.Runtime.InteropServices;

namespace Aura.Core.Hardware;

/// <summary>
/// Включено ли аппаратное планирование GPU (HAGS) на выбранной карте или в системе.
///
/// От этого зависит, можно ли Aura встать в очередь видеокарты впереди игры. OBS
/// ставит себе класс приоритета REALTIME, и под тяжёлой игрой это и держит запись
/// плавной. Но при включённом HAGS у NVIDIA описаны зависания NVENC с REALTIME,
/// когда видеопамять почти полна, поэтому тогда OBS остаётся на HIGH. Aura так же.
///
/// Спрашиваем сам драйвер (D3DKMTQueryAdapterInfo, KMTQAITYPE_WDDM_2_7_CAPS), а
/// не реестр: ключа HwSchMode может не быть вовсе, и тогда решает умолчание.
/// </summary>
internal static class GpuScheduling
{
    public static bool? HagsEnabled(long? adapterLuid = null) =>
        HagsEnabled(adapterLuid, Enumerate, ReadHags, Close);

    internal delegate int EnumerateAdapters(Span<AdapterInfo> adapters);

    // Для хоста нужен ответ строго по его LUID. Для всего приложения можно
    // считать HAGS выключенным только при подтверждении от каждой карты.
    internal static bool? HagsEnabled(long? adapterLuid, EnumerateAdapters enumerate,
                                     Func<uint, bool?> read, Action<uint> close)
    {
        AdapterInfo[] adapters = [];
        try
        {
            int capacity = enumerate(Span<AdapterInfo>.Empty);
            if (capacity <= 0) return null;
            adapters = new AdapterInfo[capacity];
            int count = enumerate(adapters);
            if (count <= 0 || count > capacity) return null;

            bool matched = false, unknown = false;
            foreach (ref readonly var adapter in adapters.AsSpan(0, count))
            {
                if (adapterLuid.HasValue && adapter.Luid != adapterLuid.Value) continue;
                matched = true;
                bool? enabled = adapter.Handle == 0 ? null : read(adapter.Handle);
                if (enabled == true) return true;
                if (enabled is null) unknown = true;
            }
            return matched && !unknown ? false : null;
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("GPU", $"Не удалось определить HAGS: {ex.Message}");
            return null;
        }
        finally
        {
            // Перечисление открывает сразу все дескрипторы, в том числе у
            // пропущенных карт. Ошибка освобождения одной не затрагивает другие.
            foreach (ref readonly var adapter in adapters.AsSpan())
            {
                if (adapter.Handle == 0) continue;
                try { close(adapter.Handle); }
                catch (Exception ex) { Logging.Log.Warn("GPU", $"Закрытие видеокарты: {ex.Message}"); }
            }
        }
    }

    private static unsafe int Enumerate(Span<AdapterInfo> adapters)
    {
        fixed (AdapterInfo* ptr = adapters)
        {
            var e = new Enum2 { NumAdapters = (uint)adapters.Length, Adapters = (IntPtr)ptr };
            return D3DKMTEnumAdapters2(ref e) == 0 ? checked((int)e.NumAdapters) : -1;
        }
    }

    private static unsafe bool? ReadHags(uint handle)
    {
        int caps = 0;
        var query = new Query { Adapter = handle, Type = Wddm27Caps, Data = (IntPtr)(&caps), Size = sizeof(int) };
        return D3DKMTQueryAdapterInfo(ref query) == 0 ? (caps & 0b10) != 0 : null; // HwSchEnabled
    }

    private static void Close(uint handle)
    {
        var close = new CloseAdapter { Handle = handle };
        int status = D3DKMTCloseAdapter(ref close);
        if (status != 0) Logging.Log.Warn("GPU", $"D3DKMTCloseAdapter вернул 0x{status:X8}");
    }

    private const int Wddm27Caps = 70;   // KMTQAITYPE_WDDM_2_7_CAPS

    // LUID в D3DKMT_ADAPTERINFO выровнен по 4 байтам, даже в процессе x64.
    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterInfo
    {
        public uint Handle;
        public uint Low;
        public int High;
        public uint NumOfSources;
        public int PrecisePresentRegions;
        public readonly long Luid => ((long)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Enum2 { public uint NumAdapters; public IntPtr Adapters; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Query { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CloseAdapter { public uint Handle; }

    [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref Enum2 e);
    [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref Query q);
    [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref CloseAdapter c);
}
