using Aura.Core.Settings;
using Vortice.DXGI;
using Aura.Core.Interop;

namespace Aura.Core.Capture;

public sealed record MonitorDescription(int Index, string Label, int Width, int Height, bool IsPrimary)
{
    internal static string DisplayName(int index, int width, int height, bool primary) =>
        width == 0 ? Loc.Text("Мониторы недоступны", "No displays available")
        : Loc.English ? $"Monitor {index + 1} ({width}×{height}){(primary ? ", primary" : "")}"
                      : $"Монитор {index + 1} ({width}×{height}){(primary ? ", основной" : "")}";
    public int RefreshHz { get; init; }
    public string DeviceId { get; init; } = "";
}

/// <summary>Список мониторов для комбобокса настроек — тот же порядок DXGI, что у захвата.</summary>
public static class MonitorEnumerator
{
    public static List<MonitorDescription> Enumerate()
    {
        var result = new List<MonitorDescription>();
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
            {
                using (adapter)
                    for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
                        using (output)
                        {
                            var d = output.Description;
                            int w = d.DesktopCoordinates.Right - d.DesktopCoordinates.Left;
                            int h = d.DesktopCoordinates.Bottom - d.DesktopCoordinates.Top;
                            bool primary = d.DesktopCoordinates.Left == 0 && d.DesktopCoordinates.Top == 0;
                            int idx = result.Count;
                            var mode = new NativeMethods.DEVMODEW
                            {
                                dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.DEVMODEW>()
                            };
                            int hz = NativeMethods.EnumDisplaySettingsW(d.DeviceName, NativeMethods.ENUM_CURRENT_SETTINGS, ref mode)
                                && mode.dmDisplayFrequency is > 1 and < 10000 ? (int)mode.dmDisplayFrequency : 0;
                            result.Add(new MonitorDescription(idx, MonitorDescription.DisplayName(idx, w, h, primary), w, h, primary) { RefreshHz = hz, DeviceId = MonitorLayout.DeviceId(d.DeviceName) });
                        }
            }
        }
        catch (Exception ex)
        {
            // Список короче настоящего — это молча сдвинутые индексы в настройках:
            // пользователь выбирает «Монитор 2», а пишется совсем другой экран.
            Logging.Log.Warn("Capture",
                $"Перечисление мониторов оборвалось на {result.Count}-м: {ex.Message}");
            result.Clear();
        }
        if (result.Count == 0)
            result.Add(new MonitorDescription(0, Loc.Text("Мониторы недоступны", "No displays available"), 0, 0, false));
        return result;
    }
}
