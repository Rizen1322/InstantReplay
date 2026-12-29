using System.Runtime.InteropServices;

namespace Aura.Core.Hardware;

/// <summary>
/// Загрузка движков видеокарты, как в диспетчере задач: 3D (игра) и Video Encode
/// (NVENC). Счётчики Windows «GPU Engine», средние за время между замерами.
///
/// ЗАЧЕМ. Время отправки кадра в NVENC растёт не только когда занят сам NVENC: его
/// тормозят и синхронизация Direct3D, и копии текстур, и очередь драйвера. По двум
/// цифрам сразу видно разницу: «3D 99%, Encode 35%» значит видеокарту задушила
/// игра, «3D 80%, Encode 100%» значит не вытягивает сам кодировщик.
///
/// Диспетчер задач показывает для движка сумму по всем процессам, для типа движка
/// самый загруженный из движков этого типа. Так же и здесь. Замер раз в минуту
/// стоит доли миллисекунды; если счётчиков нет, класс просто молчит.
/// </summary>
internal sealed class GpuEngineLoad : IDisposable
{
    private IntPtr _query;
    private IntPtr _counter3D, _counterEncode, _counterCopy, _dedicated;
    private readonly long? _adapter;
    private bool _primed;

    public GpuEngineLoad(long? adapterLuid = null)
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
            if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out _counter3D) != 0)
                _counter3D = IntPtr.Zero;
            if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*engtype_VideoEncode)\Utilization Percentage", IntPtr.Zero, out _counterEncode) != 0)
                _counterEncode = IntPtr.Zero;
            if (adapterLuid is long luid)
            {
                _adapter = luid;
                if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*engtype_Copy)\Utilization Percentage", IntPtr.Zero, out _counterCopy) != 0)
                    _counterCopy = IntPtr.Zero;
                if (PdhAddEnglishCounterW(_query, $@"\GPU Adapter Memory({GpuEngineReading.AdapterName(luid)}0)\Dedicated Usage", IntPtr.Zero, out _dedicated) != 0)
                    _dedicated = IntPtr.Zero;
            }
            _primed = PdhCollectQueryData(_query) == 0;
        }
        catch { Dispose(); }
    }

    /// <summary>Загрузка с прошлого вызова, проценты; null — счётчики недоступны.</summary>
    public (double Graphics, double Encode)? Sample(long? adapterLuid)
    {
        if (_query == IntPtr.Zero || adapterLuid is null) return null;
        try
        {
            bool hadBaseline = _primed;
            _primed = PdhCollectQueryData(_query) == 0;
            return hadBaseline && _primed ? ReadPair(adapterLuid, _counter3D, _counterEncode, ReadLoad) : null;
        }
        catch { return null; }
    }

    // У обоих счётчиков маска всех GPU. Берём один LUID из текущей сессии,
    // даже если предыдущий замер был на другой карте с тем же младшим DWORD.
    internal static (double Graphics, double Encode)? ReadPair(long? adapterLuid, IntPtr graphicsCounter,
        IntPtr encodeCounter, Func<IntPtr, long?, GpuEngineReading> read)
    {
        if (adapterLuid is null) return null;
        var graphics = read(graphicsCounter, adapterLuid);
        var encode = read(encodeCounter, adapterLuid);
        return graphics is { Failed: false, AdapterPeak: double g } &&
               encode is { Failed: false, AdapterPeak: double e } ? (g, e) : null;
    }

    // В отличие от DXGI CurrentUsage здесь видна память всех процессов на адаптере захвата.
    public string SampleAdapter()
    {
        if (_query == IntPtr.Zero || _adapter is null || PdhCollectQueryData(_query) != 0)
            return "GPU нет данных";
        string Percent(IntPtr counter)
        {
            var reading = ReadLoad(counter, _adapter);
            return reading.Format(reading.AdapterPeak);
        }
        string memory = "н/д";
        if (_dedicated != IntPtr.Zero &&
            PdhGetFormattedCounterValue(_dedicated, PdhFmtDouble, IntPtr.Zero, out var reading) == 0 &&
            reading.Status is PdhCstatusValidData or PdhCstatusNewData)
            memory = $"{reading.Value / 1048576:F0} МБ";
        return $"GPU 3D {Percent(_counter3D)}, Copy {Percent(_counterCopy)}, Encode {Percent(_counterEncode)}, VRAM всего занято {memory}";
    }

    internal static GpuEngineReading ReadLoad(IntPtr counter, long? adapterLuid)
    {
        if (counter == IntPtr.Zero) return GpuEngineReading.Error;
        uint size = 0, count = 0;
        int status = PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref size, ref count, IntPtr.Zero);
        if (status == 0 && count == 0) return default;
        if (status != PdhMoreData || size == 0) return GpuEngineReading.Error;
        IntPtr buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (PdhGetFormattedCounterArrayW(counter, PdhFmtDouble, ref size, ref count, buffer) != 0)
                return GpuEngineReading.Error;
            var perEngine = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            int itemSize = Marshal.SizeOf<PdhFmtCounterValueItemDouble>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItemDouble>(buffer + i * itemSize);
                if (item.CStatus is not (PdhCstatusValidData or PdhCstatusNewData)) continue;
                string name = Marshal.PtrToStringUni(item.Name) ?? "";
                int luid = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                string engine = luid >= 0 ? name[luid..] : name;
                perEngine[engine] = perEngine.GetValueOrDefault(engine) + item.Value;
            }
            return GpuEngineReading.From(perEngine, adapterLuid);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }


    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }

    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhCstatusValidData = 0, PdhCstatusNewData = 1;
    private const int PdhMoreData = unchecked((int)0x800007D2);

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        public uint Status;
        public double Value;
    }

    [DllImport("pdh.dll")]
    private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItemDouble
    {
        public IntPtr Name;
        public uint CStatus;
        public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    internal static extern int PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    internal static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    internal static extern int PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    internal static extern int PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize,
                                                          ref uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    internal static extern int PdhCloseQuery(IntPtr query);
}

/// <summary>
/// Насколько видеокарта сейчас занята работой нашего процесса: самый загруженный
/// из её движков (3D, копирование, Video Encode) по счётчикам Windows для PID Aura.
///
/// ЗАЧЕМ. Когда энкодер молчит, по одному таймеру не понять, мёртв он или ждёт
/// очереди за игрой. Если наши движки заняты, видеокарта работает над нашими
/// кадрами, просто медленно: это голодание, пересобирать нечего. Замер нужен
/// только в такие секунды, поэтому первый вызов лишь запускает счёт.
/// </summary>
internal sealed class GpuProcessActivity : IDisposable
{
    private readonly GpuCounterQuery? _query;

    public GpuProcessActivity()
    {
        int pid = Environment.ProcessId;
        _query = GpuCounterQuery.TryCreate($@"\GPU Engine(pid_{pid}_*)\Utilization Percentage");
    }

    /// <summary>Загрузка самого занятого нашего движка с прошлого вызова, %; null — замера ещё нет.</summary>
    public GpuEngineReading Sample(long? adapterLuid) => _query?.Sample(adapterLuid) ?? GpuEngineReading.Error;

    public void Reset() => _query?.Reset();

    public void Dispose() => _query?.Dispose();
}

/// <summary>Один счётчик «GPU Engine» по шаблону экземпляров: самый занятый движок.</summary>
internal sealed class GpuCounterQuery : IDisposable
{
    private IntPtr _query, _counter;
    private bool _primed;

    private GpuCounterQuery(IntPtr query, IntPtr counter) { _query = query; _counter = counter; }

    public static GpuCounterQuery? TryCreate(string path)
    {
        try
        {
            if (GpuEngineLoad.PdhOpenQueryW(null, IntPtr.Zero, out IntPtr query) != 0) return null;
            if (GpuEngineLoad.PdhAddEnglishCounterW(query, path, IntPtr.Zero, out IntPtr counter) != 0)
            {
                GpuEngineLoad.PdhCloseQuery(query);
                return null;
            }
            return new GpuCounterQuery(query, counter);
        }
        catch { return null; }
    }

    /// <summary>Первый вызов запускает счёт и возвращает null.</summary>
    public GpuEngineReading Sample(long? adapterLuid)
    {
        if (_query == IntPtr.Zero) return GpuEngineReading.Error;
        try
        {
            if (GpuEngineLoad.PdhCollectQueryData(_query) != 0) return GpuEngineReading.Error;
            if (!_primed) { _primed = true; return default; }
            return GpuEngineLoad.ReadLoad(_counter, adapterLuid);
        }
        catch (Exception) { return GpuEngineReading.Error; }
    }


    public void Reset() => _primed = false;

    public void Dispose()
    {
        if (_query != IntPtr.Zero) GpuEngineLoad.PdhCloseQuery(_query);
        _query = IntPtr.Zero;
    }
}
