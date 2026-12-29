using System.Diagnostics;
using Aura.Core.Interop;
using Aura.Core.Logging;

namespace Aura.Core.Capture;

/// <summary>
/// Нужен ли обход WGC для игры на переднем плане (см. CaptureBackendPolicy.OpenGlEvidence).
/// Список модулей чужого процесса читается долго, а спрашивают раз в две секунды,
/// поэтому ответ запоминается на окно. При запуске GoldSrc окно может
/// появиться раньше hw.dll — повторяем проверку на следующем тике трекера.
/// </summary>
internal static class OpenGlProcessProbe
{
    private static readonly object Sync = new();
    private static (GameCaptureTarget Target, bool OpenGl, long CheckedMs)? _last;

    /// <summary>Жив ли тот самый процесс: PID мог достаться другому, поэтому сверяем и время запуска.</summary>
    public static bool IsAlive(int processId, long startTicks)
    {
        if (processId <= 0) return false;
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch { return false; }
    }

    public static bool UsesOpenGl(GameCaptureTarget? target)
    {
        if (target is not GameCaptureTarget game) return false;
        lock (Sync)
        {
            long now = Environment.TickCount64;
            bool sameWindow = _last is { } previous && previous.Target.HasSameIdentity(game);
            if (sameWindow && _last is { } cached)
            {
                bool waitingForGoldSrc = !cached.OpenGl && CaptureBackendPolicy.IsGoldSrcExecutable(game.ExecutableName);
                if (now - cached.CheckedMs < (waitingForGoldSrc ? 1_500 : 10_000)) return cached.OpenGl;
            }

            bool openGl = false;
            try
            {
                using Process process = Process.GetProcessById(game.ProcessId);
                if (process.StartTime.ToUniversalTime().Ticks != game.ProcessStartTicks) return false;
                NativeMethods.GetWindowThreadProcessId(game.Hwnd, out uint pid);
                if (pid != game.ProcessId) return false;
                var modules = process.Modules.Cast<ProcessModule>().Select(m => m.ModuleName ?? "");
                var evidence = CaptureBackendPolicy.OpenGlEvidence(game.ExecutableName, modules);
                openGl = evidence is not null;
                if (!sameWindow || _last?.OpenGl != openGl)
                    Log.Info("Capture", $"{game.ExecutableName}, PID {pid}: обход WGC для OpenGL — {evidence ?? "нет оснований"}");
            }
            catch (Exception ex)
            {
                // Защищённое или закрытое окно даёт отрицательный результат.
                // Повторный опрос того же окна не должен засорять журнал.
                if (!sameWindow || _last?.OpenGl == true)
                    Log.Info("Capture", $"Не определён режим OpenGL для {game.ExecutableName}: {ex.Message}");
            }

            _last = (game, openGl, now);
            return openGl;
        }
    }
}
