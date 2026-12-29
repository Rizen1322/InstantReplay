using Vortice.Direct3D11;

namespace Aura.Core.Encoding;

/// <summary>
/// Бюджет поверхностей, выделяемых приложением. Внутренние буферы драйвера,
/// выравнивание и текстуры самого источника измеряются отдельно через DXGI.
/// </summary>
internal readonly record struct EncoderSurfaceBudget(
    long LimitBytes, long FrameBytes, int Inputs, int Repeats, int Slots, int QueueLength)
{
    internal const long CeilingBytes = 220L << 20;
    private const int MinimumTransferSlots = 3; // кадр в работе и два в очереди
    private const int MinimumMftSlots = 6;      // четыре входа MFT и два в очереди

    public long CapacityBytes => FrameBytes * (Inputs + Repeats + Slots);
    public bool OverBudget => CapacityBytes > LimitBytes;

    internal static long Available(ID3D11Device device)
    {
        if (Capture.GpuInfo.Usage(device) is not { BudgetMb: > 0 } usage) return CeilingBytes;
        return Available((long)usage.BudgetMb << 20, (long)usage.UsedMb << 20);
    }

    internal static long Available(long budget, long used) =>
        Math.Min(CeilingBytes, Math.Min((long)(budget * .15), Math.Max(0, budget - used)));

    internal static long Size(int width, int height, bool tenBit) =>
        checked((long)width * height * 3 / (tenBit ? 1 : 2));

    // Финальный минимум с учётом B-кадров и lookahead устанавливает NVENC.
    // После открытия вычитаем уже фактически выделенное число входов.
    internal static int RequestedInputs(long limit, int width, int height, bool tenBit, bool pull, int preferred)
    {
        long frames = limit / Math.Max(1, Size(width, height, tenBit));
        return (int)Math.Clamp(frames - (pull ? 2 : 1) - MinimumTransferSlots, 4L, Math.Max(4, preferred));
    }

    internal static EncoderSurfaceBudget Plan(long limit, int width, int height, bool tenBit, bool pull,
                                             int inputs = 0, int minSlots = 0, int maxSlots = 96)
    {
        long frame = Math.Max(1, Size(width, height, tenBit));
        int repeats = pull ? 2 : 1;
        int minimum = Math.Max(minSlots, Math.Min(inputs > 0 ? MinimumTransferSlots : MinimumMftSlots, maxSlots));
        int slots = (int)Math.Clamp(limit / frame - inputs - repeats, minimum, Math.Max(minimum, maxSlots));
        // MFT удерживает слот до возврата образца. В NVENC вход отдельный,
        // передаточный слот свободен сразу после копирования.
        int reserve = inputs > 0 ? Math.Clamp(slots / 3, 1, 4) : Math.Clamp(slots / 2, 4, 8);
        return new(limit, frame, inputs, repeats, slots, Math.Max(1, slots - reserve));
    }

    internal string Describe(int allocated, int allocatedRepeats)
    {
        long allocatedBytes = FrameBytes * (allocated + allocatedRepeats + Inputs);
        return $"пул {allocated}/{Slots}, входов NVENC {Inputs}, CFR {allocatedRepeats}/{Repeats}, " +
               $"пиксели созданных поверхностей {allocatedBytes / 1048576d:F1} МиБ, " +
               $"ёмкость {CapacityBytes / 1048576d:F1} МиБ, ориентир {LimitBytes / 1048576d:F1} МиБ";
    }
}
