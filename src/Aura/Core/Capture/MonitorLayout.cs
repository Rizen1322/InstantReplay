using Vortice.DXGI;
using Aura.Core.Interop;

namespace Aura.Core.Capture;

/// <summary>
/// Где физически находятся мониторы и с каким масштабом.
///
/// Нужно оверлею выделения области: кадр приходит в физических пикселях от DXGI,
/// а окно WPF живёт в аппаратно-независимых. Без границ монитора и его DPI оверлей
/// на втором мониторе или при масштабе 125% ложится мимо.
///
/// Перечисление выходов здесь своё, а не из источника захвата: оверлею нельзя
/// зависеть от работающего конвейера — скриншот области делается и при выключенном
/// буфере. Порядок обхода тот же (адаптеры, внутри — выходы), поэтому индекс
/// монитора совпадает с тем, что выбран в настройках записи.
///
/// Список ненадолго кэшируется: снимок области спрашивает и монитор под курсором, и
/// границы этого монитора, то есть обходил бы адаптеры дважды подряд. Мониторы за
/// две секунды не переезжают, а смена конфигурации всё равно догонит следующий вызов.
/// </summary>
public static class MonitorLayout
{
    internal static string DeviceId(string deviceName)
    {
        var display = new NativeMethods.DISPLAY_DEVICE
        {
            cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>()
        };
        return NativeMethods.EnumDisplayDevicesW(deviceName, 0, ref display, 1) && !string.IsNullOrEmpty(display.DeviceID)
            ? display.DeviceID : deviceName;
    }

    public static string IdentityFor(int monitorIndex)
    {
        var monitors = Monitors(refresh: true);
        if ((uint)monitorIndex >= (uint)monitors.Count)
            throw new InvalidOperationException("Выбранный монитор отключён. Выберите экран в настройках захвата.");
        return DeviceId(monitors[monitorIndex].DeviceName);
    }

    public static int Resolve(int monitorIndex, string? deviceId)
    {
        var monitors = Monitors(refresh: true);
        return MonitorSelection.Resolve(monitors.Select(m => DeviceId(m.DeviceName)).ToArray(), monitorIndex, deviceId);
    }

    internal static int RefreshRateFor(int monitorIndex)
    {
        var monitors = Monitors();
        if ((uint)monitorIndex >= (uint)monitors.Count) return 0;
        var mode = new NativeMethods.DEVMODEW
        {
            dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.DEVMODEW>()
        };
        return NativeMethods.EnumDisplaySettingsW(monitors[monitorIndex].DeviceName,
            NativeMethods.ENUM_CURRENT_SETTINGS, ref mode) && mode.dmDisplayFrequency is > 1 and < 10000
            ? (int)mode.dmDisplayFrequency : 0;
    }
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(2);
    private static readonly object Sync = new();
    private static List<(IntPtr Handle, NativeMethods.RECT Bounds, string DeviceName)>? _cache;
    private static DateTime _cachedAt;

    /// <summary>Границы в физических пикселях и масштаб (1.0 = 96 DPI). Пусто — монитор не найден.</summary>
    public static (int X, int Y, int Width, int Height, double Scale)? For(int monitorIndex)
    {
        var monitors = Monitors();
        if ((uint)monitorIndex >= (uint)monitors.Count) return null;

        var (handle, bounds, _) = monitors[monitorIndex];

        double scale = 1.0;
        // MDT_EFFECTIVE_DPI: сбой не критичен — просто останемся на 100%
        if (NativeMethods.GetDpiForMonitor(handle, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            scale = dpiX / 96.0;

        return (bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, scale);
    }

    /// <summary>
    /// Разрешение рабочего стола, выбранное пользователем, а не текущий режим экрана.
    ///
    /// ЗАЧЕМ. Размер записи раньше брался из текущего режима. Игра в растянутом 4:3
    /// переключает экран между своим разрешением и разрешением рабочего стола при
    /// каждом сворачивании, а вместе с режимом менялся формат видео, и буфер повтора
    /// приходилось очищать: кадры разного размера в одном файле не склеить. Режим
    /// из реестра игра не трогает, поэтому размер записи от него стабилен весь сеанс.
    ///
    /// null — режим прочитать не удалось, вызывающий возьмёт текущие границы.
    /// </summary>
    public static (int Width, int Height)? DesktopModeFor(int monitorIndex)
    {
        var monitors = Monitors();
        if ((uint)monitorIndex >= (uint)monitors.Count) return null;
        string device = monitors[monitorIndex].DeviceName;
        if (string.IsNullOrEmpty(device)) return null;

        var mode = new NativeMethods.DEVMODEW
        {
            dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.DEVMODEW>()
        };
        if (!NativeMethods.EnumDisplaySettingsW(device, NativeMethods.ENUM_REGISTRY_SETTINGS, ref mode) ||
            mode.dmPelsWidth == 0 || mode.dmPelsHeight == 0)
            return null;

        // DEVMODE dimensions already describe the oriented desktop, unlike the raw DDA surface.
        return ((int)mode.dmPelsWidth, (int)mode.dmPelsHeight);
    }

    /// <summary>
    /// Монитор, на котором сейчас курсор. Скриншот должен сниматься там, где человек
    /// работает, а не там, куда настроена запись: настройка записи привязана к игре,
    /// а скриншот делают где угодно.
    /// null — определить не удалось, вызывающий останется на своём мониторе.
    /// </summary>
    public static int? IndexUnderCursor()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var point)) return null;

            var monitors = Monitors();
            for (int i = 0; i < monitors.Count; i++)
            {
                var r = monitors[i].Bounds;
                if (point.X >= r.Left && point.X < r.Right && point.Y >= r.Top && point.Y < r.Bottom)
                    return i;
            }
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("Capture", $"Не удалось определить монитор под курсором: {ex.Message}");
        }
        return null;
    }

    private static List<(IntPtr Handle, NativeMethods.RECT Bounds, string DeviceName)> Monitors(bool refresh = false)
    {
        lock (Sync)
        {
            if (!refresh && _cache is not null && DateTime.UtcNow - _cachedAt < CacheLifetime) return _cache;

            var list = new List<(IntPtr, NativeMethods.RECT, string)>();
            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
                {
                    using (adapter)
                        for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
                            using (output)
                            {
                                var description = output.Description;
                                var c = description.DesktopCoordinates;
                                list.Add((description.Monitor, new NativeMethods.RECT
                                {
                                    Left = c.Left, Top = c.Top, Right = c.Right, Bottom = c.Bottom
                                }, description.DeviceName ?? ""));
                            }
                }
            }
            catch (Exception ex)
            {
                // Неполный список молча уводит запись на другой монитор: индексы
                // сдвигаются, и «второй монитор» в настройках указывает не туда.
                Logging.Log.Warn("Capture",
                    $"Перечисление мониторов оборвалось на {list.Count}-м: {ex.Message}");
                throw new InvalidOperationException("Не удалось получить полный список мониторов", ex);
            }

            _cache = list;
            _cachedAt = DateTime.UtcNow;
            return list;
        }
    }
}
