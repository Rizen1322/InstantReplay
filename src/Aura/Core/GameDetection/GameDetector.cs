using System.Diagnostics;
using Aura.Core.Interop;
using Aura.Core.Logging;

namespace Aura.Core.GameDetection;

/// <summary>
/// Определение игры по активному окну.
/// Порядок: своё окно и заведомо неигровые программы → «Desktop», затем словарь
/// известных игр, затем название из ресурсов exe, затем имя процесса.
/// Результат — имя папки: Videos\Aura\&lt;Игра&gt;\replay_*.mp4.
///
/// Сами списки живут в <see cref="GameDatabase"/> и дополняются файлом games.json.
///
/// РЕЗУЛЬТАТ КЭШИРУЕТСЯ. Движок спрашивает игру раз в две секунды всё время работы
/// буфера, а разрешение имени для незнакомой программы стоит дорого: MainModule
/// перечисляет модули процесса, FileVersionInfo открывает exe и читает его ресурсы.
/// Пока на переднем плане то же окно того же процесса, ответ берётся из кэша —
/// причём без обращения к списку процессов системы.
/// </summary>
public static class GameDetector
{
    private static ForegroundCache _cache = CreateCache();
    private static readonly string SelfProcess = GetSelfName();

    // Только данные процесса и базы переживают очередной опрос. Полноэкранный
    // режим может измениться при прежних PID и HWND в обе стороны.
    internal sealed class GameName(string name, bool requiresFullscreen = false, string? path = null)
    {
        private string? _displayName;

        public string ForWindow(IntPtr hwnd, Func<IntPtr, bool> coversMonitor)
        {
            if (requiresFullscreen && !coversMonitor(hwnd)) return "Desktop";
            // Чтение ресурсов EXE по-прежнему не требуется для обычного окна.
            return _displayName ??= path is null ? name : ReadDisplayName(name, path);
        }
    }

    internal sealed class ForegroundCache(Func<uint, GameName> resolve, Func<IntPtr, bool> coversMonitor)
    {
        private sealed record Entry(uint Pid, IntPtr Window, GameName Game);
        private Entry? _last;

        public string Lookup(uint pid, IntPtr hwnd)
        {
            var entry = Volatile.Read(ref _last);
            if (entry is null || entry.Pid != pid || entry.Window != hwnd)
            {
                entry = new Entry(pid, hwnd, resolve(pid));
                Volatile.Write(ref _last, entry);
            }
            return entry.Game.ForWindow(hwnd, coversMonitor);
        }
    }

    private static ForegroundCache CreateCache()
    {
        var database = GameDatabase.Load();
        return new ForegroundCache(pid => Resolve(pid, database), CoversMonitor);
    }

    private static string GetSelfName()
    {
        try { using var self = Process.GetCurrentProcess(); return self.ProcessName; }
        catch { return "aura"; }
    }

    /// <summary>Перечитать games.json и сбросить кэш — после правки списков вручную.</summary>
    public static void ReloadDatabase() => Volatile.Write(ref _cache, CreateCache());

    public static string DetectForegroundGame()
    {
        try
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "Desktop";
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == 0 ? "Desktop" : Volatile.Read(ref _cache).Lookup(pid, hwnd);
        }
        catch (Exception ex)
        {
            Log.Warn("GameDetect", ex.Message);
            return "Desktop";
        }
    }

    private static GameName Resolve(uint pid, GameDatabase database)
    {
        using var proc = Process.GetProcessById((int)pid);
        string exe = proc.ProcessName;
        if (database.TryGetGame(exe, out var known)) return new(Sanitize(known));
        if (exe.Equals(SelfProcess, StringComparison.OrdinalIgnoreCase) || database.IsIgnored(exe))
            return new("Desktop");

        string? path = null;
        try { path = proc.MainModule?.FileName; }
        catch { /* MainModule недоступен у процессов с более высокими правами */ }
        if (IsWindowsComponent(path)) return new("Desktop");
        if (SteamFolderName(path) is { } steamName) return new(Sanitize(steamName));
        return new(Sanitize(exe), requiresFullscreen: !IsGameLibraryPath(path), path: path);
    }

    private static string ReadDisplayName(string fallback, string path)
    {
        try
        {
            string? desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 60) return Sanitize(desc.Trim());
        }
        catch { /* Нет доступа к ресурсам EXE, остаётся имя процесса. */ }
        return fallback;
    }

    /// <summary>Куда ставят игры магазины и лаунчеры.</summary>
    private static readonly string[] GameLibraryMarkers =
    [
        @"\steamapps\common\", @"\Epic Games\", @"\Riot Games\", @"\XboxGames\",
        @"\GOG Games\", @"\GOG Galaxy\Games\", @"\Ubisoft Game Launcher\games\",
        @"\EA Games\", @"\Rockstar Games\", @"\Wargaming.net\", @"\Lesta\",
        @"\VK Play\", @"\itch\apps\", @"\Battle.net\", @"\WindowsApps\",
    ];

    internal static bool IsGameLibraryPath(string? path) =>
        !string.IsNullOrEmpty(path) &&
        GameLibraryMarkers.Any(marker => path.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>«…\steamapps\common\Dead by Daylight\…» даёт «Dead by Daylight».</summary>
    internal static string? SteamFolderName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        const string marker = @"\steamapps\common\";
        int at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        string rest = path[(at + marker.Length)..];
        int slash = rest.IndexOf('\\');
        return slash > 0 ? rest[..slash] : null;
    }

    /// <summary>Окно закрывает весь свой монитор: полноэкранная или безрамочная игра.</summary>
    private static bool CoversMonitor(IntPtr hwnd)
    {
        try
        {
            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                    out var window, System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.RECT>()) != 0)
                return false;
            var monitor = NativeMethods.MonitorFromWindow(hwnd, 2);
            var info = new NativeMethods.MONITORINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };
            if (!NativeMethods.GetMonitorInfoW(monitor, ref info)) return false;
            var m = info.rcMonitor;
            return window.Left <= m.Left + 2 && window.Top <= m.Top + 2 &&
                   window.Right >= m.Right - 2 && window.Bottom >= m.Bottom - 2;
        }
        catch { return false; }
    }

    /// <summary>Программа лежит в системных папках Windows — служебное окно, а не игра.</summary>
    private static bool IsWindowsComponent(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return windows.Length > 0 && path.StartsWith(Path.TrimEndingDirectorySeparator(windows) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Имя папки без запрещённых символов.</summary>
    internal static string Sanitize(string name) => Storage.FileNaming.GameFolder(name);
}
