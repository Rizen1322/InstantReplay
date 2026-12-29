namespace Aura.Core.Hardware;

/// <summary>Пустые показания не означают нулевую загрузку. Отказ PDH выделен отдельно.</summary>
internal readonly record struct GpuEngineReading(double? AdapterPeak, double? SystemPeak, bool Failed = false)
{
    internal static GpuEngineReading Error => new(null, null, true);
    internal static string AdapterName(long luid) =>
        $"luid_0x{unchecked((uint)(luid >> 32)):X8}_0x{unchecked((uint)luid):X8}_phys_";

    internal static GpuEngineReading From(Dictionary<string, double> perEngine, long? adapterLuid)
    {
        string? prefix = adapterLuid is long luid ? AdapterName(luid) : null;
        double? adapter = null, system = null;
        foreach (var (engine, value) in perEngine)
        {
            if (!double.IsFinite(value) || value < 0) continue;
            double percent = Math.Min(100, value);
            system = Math.Max(system ?? 0, percent);
            if (prefix is not null && engine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                adapter = Math.Max(adapter ?? 0, percent);
        }
        return new(adapter, system);
    }

    // Не переносим последнюю высокую нагрузку на исчезнувший адаптер.
    internal GpuEngineReading Accumulate(GpuEngineReading sample) => sample.Failed ? Error : new(
        sample.AdapterPeak is double a ? Math.Max(a, AdapterPeak ?? 0) : null,
        sample.SystemPeak is double s ? Math.Max(s, SystemPeak ?? 0) : null);

    internal string Format(double? value) => Failed ? "ошибка счётчика" : value is double d ? $"{d:F0}%" : "нет данных";
}
