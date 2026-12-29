using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Vortice.MediaFoundation;
using Aura.Core.Logging;

namespace Aura.Core.Encoding;

/// <summary>
/// Единственная ссылка на ICodecAPI принадлежит VideoEncoder. Дополнительная
/// RCW удерживает аппаратную сессию до финализации даже после закрытия MFT.
/// И настройка при старте, и запросы рабочих потоков идут через один интерфейс.
/// После завершения всех трёх потоков владелец вызывает Release.
/// </summary>
internal sealed unsafe class CodecApi
{
    // strmif.h, ICodecAPI после IUnknown. Используем только числовые параметры.
    private const int VtIsSupported = 3, VtGetParameterRange = 5, VtGetValue = 8, VtSetValue = 9;
    private static readonly Guid Iid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private IntPtr _ptr;

    private CodecApi() { }

    public static CodecApi? For(IMFTransform transform)
    {
        try
        {
            var owner = new CodecApi();
            int hr = Marshal.QueryInterface(transform.NativePointer, in Iid, out owner._ptr);
            return hr >= 0 && owner._ptr != IntPtr.Zero ? owner : null;
        }
        catch (Exception ex)
        {
            Log.Warn("Encoder", $"ICodecAPI недоступен: {ex.Message}");
            return null;
        }
    }

    private static void** Vtable(IntPtr ptr) => *(void***)ptr;

    public bool IsSupported(Guid api)
    {
        IntPtr ptr = Volatile.Read(ref _ptr);
        if (ptr == IntPtr.Zero) return false;
        var check = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)Vtable(ptr)[VtIsSupported];
        return check(ptr, &api) == 0;
    }

    // MFT разных производителей возвращают VT_UI4 либо VT_I4 даже для
    // одного и того же свойства. Сохраняем числовое преобразование без RCW.
    private static uint? Number(ComVariant value) => value.VarType switch
    {
        VarEnum.VT_UI4 or VarEnum.VT_UINT => value.GetRawDataRef<uint>(),
        VarEnum.VT_I4 or VarEnum.VT_INT when value.GetRawDataRef<int>() >= 0 => (uint)value.GetRawDataRef<int>(),
        VarEnum.VT_UI2 => value.As<ushort>(),
        VarEnum.VT_I2 when value.As<short>() >= 0 => (uint)value.As<short>(),
        VarEnum.VT_UI1 => value.As<byte>(),
        VarEnum.VT_I1 when value.As<sbyte>() >= 0 => (uint)value.As<sbyte>(),
        VarEnum.VT_UI8 when value.As<ulong>() <= uint.MaxValue => (uint)value.As<ulong>(),
        VarEnum.VT_I8 when value.As<long>() is >= 0 and <= uint.MaxValue => (uint)value.As<long>(),
        VarEnum.VT_BOOL => value.As<bool>() ? 1u : 0u,
        _ => null
    };

    public bool TryGetUIntRange(Guid api, out uint min, out uint max)
    {
        min = max = 0;
        IntPtr ptr = Volatile.Read(ref _ptr);
        if (ptr == IntPtr.Zero) return false;
        ComVariant low = default, high = default, step = default;
        try
        {
            var range = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, ComVariant*, ComVariant*, ComVariant*, int>)
                Vtable(ptr)[VtGetParameterRange];
            if (range(ptr, &api, &low, &high, &step) != 0 ||
                Number(low) is not uint lower || Number(high) is not uint upper || upper <= lower)
                return false;
            min = lower;
            max = upper;
            return true;
        }
        finally
        {
            low.Dispose();
            high.Dispose();
            step.Dispose();
        }
    }

    private uint? Read(Guid api)
    {
        IntPtr ptr = Volatile.Read(ref _ptr);
        if (ptr == IntPtr.Zero) return null;
        ComVariant raw = default;
        try
        {
            var read = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, ComVariant*, int>)Vtable(ptr)[VtGetValue];
            return read(ptr, &api, &raw) == 0 ? Number(raw) : null;
        }
        finally { raw.Dispose(); }
    }

    public bool TryReadUInt(Guid api, out uint value)
    {
        uint? result = Read(api);
        value = result.GetValueOrDefault();
        return result.HasValue;
    }

    public void Set(Guid api, uint value, bool optional = false)
    {
        if (!SetDirect(api, value, out string error)) LogUnsupported(api, optional, error);
    }

    public void Set(Guid api, bool value, bool optional = false)
    {
        if (!SetDirectBool(api, value, out string error)) LogUnsupported(api, optional, error);
    }

    private static void LogUnsupported(Guid api, bool optional, string error)
    {
        if (optional) Log.Info("Encoder", $"ICodecAPI {api} не поддерживается энкодером");
        else Log.Warn("Encoder", $"ICodecAPI {api}: {error}");
    }

    public bool SetDirect(Guid api, uint value, out string error) =>
        Write(api, ComVariant.Create(value), out error);

    // Например, AVLowLatencyMode на NVIDIA требует VT_BOOL, а не VT_UI4.
    public bool SetDirectBool(Guid api, bool value, out string error) =>
        Write(api, ComVariant.Create(value), out error);

    private bool Write(Guid api, ComVariant value, out string error)
    {
        IntPtr ptr = Volatile.Read(ref _ptr);
        if (ptr == IntPtr.Zero) { error = "интерфейс недоступен"; return false; }
        var write = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, ComVariant*, int>)Vtable(ptr)[VtSetValue];
        int hr = write(ptr, &api, &value);
        error = hr >= 0 ? "" : $"HRESULT 0x{hr:X8}";
        return hr >= 0;
    }

    /// <summary>
    /// Прочитать настройки битрейта ОБРАТНО из энкодера.
    ///
    /// SetValue может вернуть успех и при этом ничего не изменить (так у NVIDIA
    /// проходит неподдерживаемый ключ), а режим управления битрейтом — как раз то
    /// место, где мы уже ошиблись: там годами стоял режим Quality под комментарием
    /// «CBR», и заданный битрейт игнорировался. Теперь в логе видно фактическое
    /// состояние, а не наши намерения.
    /// </summary>
    public void LogRateControl()
    {
        try
        {
            string mode = Read(CodecApiGuids.AVEncCommonRateControlMode) is uint m
                ? m switch
                {
                    0 => "CBR", 1 => "VBR с потолком", 2 => "VBR без ограничений",
                    3 => "по качеству (битрейт игнорируется!)", 4 => "VBR низкой задержки",
                    _ => $"режим {m}"
                }
                : "не читается";
            string mean = Read(CodecApiGuids.AVEncCommonMeanBitRate) is uint b
                ? $"{b / 1_000_000.0:F0} Мбит/с" : "не читается";
            string buffer = Read(CodecApiGuids.AVEncCommonBufferSize) is uint bs
                ? $"{bs / 1_000_000.0:F0} Мбит" : "по умолчанию";
            string complexity = Read(CodecApiGuids.AVEncCommonQualityVsSpeed) is uint q
                ? q.ToString() : "не читается";
            string lowLatency = Read(CodecApiGuids.AVLowLatencyMode) switch
            {
                null => "не читается", 0 => "выкл", _ => "вкл"
            };
            string gop = Read(CodecApiGuids.AVEncMPVGOPSize) is uint g ? $"{g} кадров" : "не читается";
            string maxBitrate = Read(CodecApiGuids.AVEncCommonMaxBitRate) is uint mb
                ? $"{mb / 1_000_000.0:F0} Мбит/с" : "не читается";
            Log.Info("Encoder", $"Битрейт по факту: {mode}, {mean} (пик {maxBitrate}), буфер {buffer}; " +
                                $"сложность {complexity}, low-latency {lowLatency}, GOP {gop}");
        }
        catch (Exception ex)
        {
            Log.Info("Encoder", $"Настройки битрейта не читаются обратно: {ex.Message}");
        }
    }

    /// <summary>
    /// Что из ICodecAPI этот энкодер вообще умеет. Пишем один раз при старте:
    /// набор у NVIDIA, AMD и Intel разный, и без этой строки любая настройка —
    /// гадание (так мы уже потеряли время на B-кадрах, которых у NVENC нет).
    /// </summary>
    public void LogSupport()
    {
        var yes = new List<string>();
        var no = new List<string>();
        foreach (var (name, guid) in CodecApiGuids.Probe)
            (IsSupported(guid) ? yes : no).Add(name);

        Log.Info("Encoder", $"ICodecAPI поддерживает: {string.Join(", ", yes)}");
        if (no.Count > 0) Log.Info("Encoder", $"ICodecAPI НЕ поддерживает: {string.Join(", ", no)}");
    }

    public void Release()
    {
        IntPtr ptr = Interlocked.Exchange(ref _ptr, IntPtr.Zero);
        if (ptr != IntPtr.Zero) Marshal.Release(ptr);
    }
}

/// <summary>
/// GUID'ы ICodecAPI, которых может не быть в обёртке.
/// Значения сверены с codecapi.h из Windows SDK (10.0.19041.0).
/// </summary>
internal static class CodecApiGuids
{
    public static readonly Guid AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid AVEncCommonMeanBitRate     = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid AVEncCommonBufferSize      = new("0db96574-b6a4-4c8b-8106-3773de0310cd");
    public static readonly Guid AVEncMPVGOPSize            = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid AVEncCommonLowLatency      = new("9d3ecd55-89e8-490a-970a-0c9548d5a56e");
    public static readonly Guid AVLowLatencyMode           = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid AVEncCommonMaxBitRate      = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    public static readonly Guid AVEncCommonQuality         = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    public static readonly Guid AVEncVideoEncodeQP         = new("2cb5696b-23fb-4ce1-a0f9-ef5b90fd55ca");
    public static readonly Guid AVEncVideoMinQP            = new("0ee22c6a-a37c-4568-b5f1-9d4c2b3ab886");
    public static readonly Guid AVEncVideoMaxQP            = new("3daf6f66-a6a7-45e0-a8e5-f2743f46a3a2");
    public static readonly Guid AVEncVideoForceKeyFrame    = new("398c1b98-8353-475a-9ef2-8f265d260345");
    public static readonly Guid AVEncNumWorkerThreads      = new("b0c8bf60-16f7-4951-a30b-1db1609293d6");
    public static readonly Guid AVEncAdaptiveMode          = new("4419b185-da1f-4f53-bc76-097d0c1efb1e");
    public static readonly Guid AVEncCommonQualityVsSpeed  = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    public static readonly Guid AVEncVideoMaxNumRefFrame   = new("964829ed-94f9-43b4-b74d-ef40944b69a0");

    /// <summary>
    /// Человекочитаемые имена для лога поддержки ключей.
    /// ВНИМАНИЕ: объявление обязано идти ПОСЛЕ всех Guid-полей выше. Статические
    /// инициализаторы выполняются в порядке объявления, и поле, объявленное ниже,
    /// попадёт сюда как Guid.Empty — опрос тогда честно ответит «не поддерживается»
    /// про пустой GUID. Один раз уже наступили: так «пропала» поддержка QualityVsSpeed.
    /// </summary>
    public static readonly (string Name, Guid Guid)[] Probe =
    [
        ("RateControlMode", AVEncCommonRateControlMode),
        ("MeanBitRate", AVEncCommonMeanBitRate),
        ("MaxBitRate", AVEncCommonMaxBitRate),
        ("BufferSize", AVEncCommonBufferSize),
        ("Quality", AVEncCommonQuality),
        ("QualityVsSpeed", AVEncCommonQualityVsSpeed),
        ("LowLatency", AVEncCommonLowLatency),
        ("LowLatencyMode", AVLowLatencyMode),
        ("GOPSize", AVEncMPVGOPSize),
        ("BPictureCount", AVEncMPVDefaultBPictureCount),
        ("EncodeQP", AVEncVideoEncodeQP),
        ("MinQP", AVEncVideoMinQP),
        ("MaxQP", AVEncVideoMaxQP),
        ("ForceKeyFrame", AVEncVideoForceKeyFrame),
        ("WorkerThreads", AVEncNumWorkerThreads),
        ("AdaptiveMode", AVEncAdaptiveMode),
        ("MaxNumRefFrame", AVEncVideoMaxNumRefFrame),
    ];
}
