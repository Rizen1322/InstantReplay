using Aura.Core.Interop;

namespace Aura.Core.Diagnostics;

/// <summary>
/// Карта адресного пространства процесса: сколько памяти закоммичено и КАКОГО ТИПА.
///
/// Зачем: после сохранения клипа частная память процесса вырастает на объём клипа
/// и не возвращается, при том что управляемая куча отдаёт всё до единиц мегабайт.
/// Спор «это фрагментация кучи Windows или внутренние очереди Media Foundation»
/// цифрами Private Bytes не решается — они не различают источник.
///
/// Обход VirtualQuery различает три типа областей:
/// • образы — загруженные библиотеки (код и данные DLL);
/// • отображения — файлы и разделяемая память;
/// • частные — кучи, VirtualAlloc, стеки; сюда же попадает управляемая куча,
///   поэтому из частных вычитается коммит сборщика.
///
/// Плюс крупнейшие области с их адресами: по ним видно, одна ли это гигантская
/// выделенная область (так ведёт себя драйвер или собственный аллокатор) или
/// множество сегментов кучи (тогда это действительно фрагментация).
/// </summary>
public static class MemoryMap
{
    private static IEnumerable<NativeMethods.MemoryBasicInformation> CommittedRegions()
    {
        IntPtr address = IntPtr.Zero;
        nuint length = (nuint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MemoryBasicInformation>();
        while (NativeMethods.VirtualQuery(address, out var info, length) != 0)
        {
            long next = checked((long)info.BaseAddress + (long)info.RegionSize);
            if (next <= (long)address) throw new InvalidOperationException("VirtualQuery не продвинул адрес");
            if (info.State == NativeMethods.MemCommit) yield return info;
            address = (IntPtr)next;
        }
    }

    /// <summary>Сумма частных областей, включая управляемую кучу.</summary>
    public static long PrivateCommittedBytes() => Breakdown().Private;

    public static (long Image, long Mapped, long Private, int PrivateRegions) Breakdown()
    {
        long image = 0, mapped = 0, priv = 0;
        int count = 0;
        try
        {
            foreach (var info in CommittedRegions())
            {
                long size = (long)info.RegionSize;
                if (info.Type == NativeMethods.MemImage) image += size;
                else if (info.Type == NativeMethods.MemMapped) mapped += size;
                else if (info.Type == NativeMethods.MemPrivate) { priv += size; count++; }
            }
        }
        catch (Exception ex) { Logging.Log.Warn("Memory", $"Карта адресов неполная: {ex.Message}"); }
        return (image, mapped, priv, count);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    /// <summary>Загружен ли в процесс модуль (например, libvlc.dll).</summary>
    public static bool IsModuleLoaded(string name)
    {
        try { return GetModuleHandleW(name) != IntPtr.Zero; }
        catch { return false; }
    }

    public static void Log(string when)
    {
        try
        {
            long image = 0, mapped = 0, priv = 0;
            long privSmall = 0, privMedium = 0, privLarge = 0;
            int privCount = 0;
            var regions = new List<(long Size, IntPtr Base, uint Type)>();

            foreach (var info in CommittedRegions())
            {
                long size = (long)info.RegionSize;
                switch (info.Type)
                {
                    case NativeMethods.MemImage: image += size; break;
                    case NativeMethods.MemMapped: mapped += size; break;
                    case NativeMethods.MemPrivate:
                        priv += size;
                        privCount++;
                        // Раскладка по размеру: по ней видно, ЧТО именно растёт —
                        // одна большая область (собственный аллокатор, драйвер)
                        // или россыпь мелких (обычная куча, то есть живые выделения).
                        if (size < 1L << 20) privSmall += size;
                        else if (size < 16L << 20) privMedium += size;
                        else privLarge += size;
                        if (size >= 16L * 1024 * 1024) regions.Add((size, info.AllocationBase, info.Type));
                        break;
                }
            }

            long gc = GC.GetGCMemoryInfo().TotalCommittedBytes;
            static string Mb(long b) => $"{b / (1024 * 1024)} МБ";

            // Крупные частные области объединяем по базе выделения: одна база — это
            // один вызов VirtualAlloc, то есть один сегмент кучи или один буфер.
            string top = string.Join(", ", regions
                .GroupBy(r => r.Base)
                .Select(g => g.Sum(x => x.Size))
                .OrderByDescending(x => x)
                .Take(6)
                .Select(Mb));

            WriteSummary($"Карта памяти ({when}): образы {Mb(image)}, отображения {Mb(mapped)}, " +
                 $"частные {Mb(priv)} (из них сборщик {Mb(gc)}, нативные ~{Mb(Math.Max(0, priv - gc))}); " +
                 $"крупные частные области: {(top.Length > 0 ? top : "нет")}");

            // Число областей и их раскладка по размеру. Если между двумя замерами
            // растёт ЧИСЛО областей — это живые выделения, то есть настоящая утечка.
            // Если число стоит, а объём растёт — куча просто удерживает достигнутый
            // пик и новой памяти у системы не просит.
            WriteSummary($"Частные области ({when}): всего {privCount} шт; " +
                 $"до 1 МБ — {Mb(privSmall)}, 1–16 МБ — {Mb(privMedium)}, от 16 МБ — {Mb(privLarge)}");
        }
        catch (Exception ex)
        {
            WriteSummary($"Карта памяти недоступна: {ex.Message}");
        }
    }

    private static void WriteSummary(string message) => Logging.Log.Info("Memory", message);
}
