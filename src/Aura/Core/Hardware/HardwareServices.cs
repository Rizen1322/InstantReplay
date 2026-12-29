using Aura.Core.Settings;
using System.Management;
using Aura.Core.Logging;

namespace Aura.Core.Hardware;

public sealed record HardwareInfo(
    string Cpu, int CpuCores, int CpuThreads,
    List<GpuInfo> Gpus,
    string RamTotal, List<string> RamModules,
    string Motherboard, string Os, string Display);

/// <summary>Сбор характеристик ПК через WMI (CPU/GPU/RAM/материнская плата/ОС).</summary>
public static class HardwareInfoService
{
    private static readonly object Sync = new();
    private static Task<HardwareInfo>? _collecting;

    public static Task<HardwareInfo> CollectAsync() => CollectAsync(Collect);

    internal static Task<HardwareInfo> CollectAsync(Func<HardwareInfo> collect)
    {
        lock (Sync)
        {
            if (_collecting is { IsCompleted: false }) return _collecting;
            return _collecting = Task.Run(collect);
        }
    }

    private static HardwareInfo Collect()
    {
        string cpu = "Unknown"; int cores = 0, threads = 0;
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
            foreach (ManagementObject o in s.Get())
            {
                cpu = (o["Name"] as string)?.Trim() ?? cpu;
                cores += Convert.ToInt32(o["NumberOfCores"] ?? 0);
                threads += Convert.ToInt32(o["NumberOfLogicalProcessors"] ?? 0);
            }
        }
        catch (Exception ex) { Log.Warn("HW", $"CPU WMI: {ex.Message}"); }

        // VRAM берём из DXGI (DedicatedVideoMemory) — WMI AdapterRAM uint32 и врёт для карт >4 ГБ
        var dxgiVram = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out Vortice.DXGI.IDXGIAdapter1 adapter).Success; a++)
                using (adapter)
                {
                    var d = adapter.Description1;
                    if (!dxgiVram.ContainsKey(d.Description))
                        dxgiVram[d.Description] = (long)(ulong)d.DedicatedVideoMemory;
                }
        }
        catch (Exception ex) { Log.Warn("HW", $"DXGI: {ex.Message}"); }

        var gpus = new List<GpuInfo>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, AdapterRAM FROM Win32_VideoController");
            foreach (ManagementObject o in s.Get())
            {
                string name = (o["Name"] as string)?.Trim() ?? "GPU";
                string drv = (o["DriverVersion"] as string) ?? "";
                long vram = dxgiVram.TryGetValue(name, out long dedicated) ? dedicated
                          : Convert.ToInt64(o["AdapterRAM"] ?? 0L);
                gpus.Add(new GpuInfo(name, drv, vram > 0 ? (Loc.English ? $"{Math.Round(vram / (1024.0 * 1024 * 1024)):0} GB" : $"{Math.Round(vram / (1024.0 * 1024 * 1024)):0} ГБ") : "—"));
            }
        }
        catch (Exception ex) { Log.Warn("HW", $"GPU WMI: {ex.Message}"); }

        long ramTotal = 0; uint ramSpeed = 0; var modules = new List<string>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Capacity, Speed, Manufacturer FROM Win32_PhysicalMemory");
            foreach (ManagementObject o in s.Get())
            {
                long cap = Convert.ToInt64(o["Capacity"] ?? 0L);
                ramTotal += cap;
                uint speed = Convert.ToUInt32(o["Speed"] ?? 0u);
                if (speed > ramSpeed) ramSpeed = speed;
                modules.Add((Loc.English ? $"{cap / (1024L * 1024 * 1024)} GB {(o["Manufacturer"] as string)?.Trim()} @ {speed} MHz" : $"{cap / (1024L * 1024 * 1024)} ГБ {(o["Manufacturer"] as string)?.Trim()} @ {speed} МГц"));
            }
        }
        catch (Exception ex) { Log.Warn("HW", $"RAM WMI: {ex.Message}"); }

        string mb = "Unknown";
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            foreach (ManagementObject o in s.Get())
                mb = $"{(o["Manufacturer"] as string)?.Trim()} {(o["Product"] as string)?.Trim()}";
        }
        catch (Exception ex) { Log.Warn("HW", $"MB WMI: {ex.Message}"); }

        string os = $"{Environment.OSVersion.VersionString} (x64)";
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Caption, BuildNumber FROM Win32_OperatingSystem");
            foreach (ManagementObject o in s.Get())
                os = (Loc.English ? $"{(o["Caption"] as string)?.Trim()} (build {o["BuildNumber"]})" : $"{(o["Caption"] as string)?.Trim()} (сборка {o["BuildNumber"]})");
        }
        catch (Exception ex) { Log.Warn("HW", $"Система WMI: {ex.Message}"); }
        string display = "—";
        try
        {
            var dm = new Interop.NativeMethods.DEVMODEW();
            dm.dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<Interop.NativeMethods.DEVMODEW>();
            if (Interop.NativeMethods.EnumDisplaySettingsW(null, Interop.NativeMethods.ENUM_CURRENT_SETTINGS, ref dm))
                display = (Loc.English ? $"{dm.dmPelsWidth}×{dm.dmPelsHeight} @ {dm.dmDisplayFrequency} Hz" : $"{dm.dmPelsWidth}×{dm.dmPelsHeight} @ {dm.dmDisplayFrequency} Гц");
        }
        catch (Exception ex) { Log.Warn("HW", $"Параметры экрана: {ex.Message}"); }

        string ram = (Loc.English ? $"{ramTotal / (1024.0 * 1024 * 1024):0} GB" : $"{ramTotal / (1024.0 * 1024 * 1024):0} ГБ") + (ramSpeed > 0 ? (Loc.English ? $" · {ramSpeed} MHz" : $" · {ramSpeed} МГц") : "");
        return new HardwareInfo(cpu, cores, threads, gpus, ram, modules, mb, os, display);
    }
}
