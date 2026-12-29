using Aura.Core.Logging;
using LibVLCSharp.Shared;

namespace Aura.Views;

internal static class PreviewCleanup
{
    internal static void Mute(MediaPlayer player) =>
        Run("Отключение звука", () => player.Mute = true);

    // Даже при ошибке Stop или Dispose у VLC остальные ресурсы остаются нашими.
    internal static void Run(string operation, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) { Log.Warn("Editor", $"{operation}: {ex.Message}"); }
    }

    internal static void ReleaseMedia(MediaPlayer? player, Media? media, bool disposePlayer)
    {
        if (player is not null)
        {
            Run("Остановка предпросмотра", player.Stop);
            if (disposePlayer) Run("Закрытие плеера", player.Dispose);
        }
        if (media is not null) Run("Закрытие медиа", media.Dispose);
    }
}
