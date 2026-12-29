using Aura.Core.Logging;

namespace Aura.Core.Library;

/// <summary>
/// Убираем только принадлежащую клипу миниатюру и опустевший каталог игры.
/// Даже точное совпадение имени .mp4.part не доказывает принадлежность.
/// Незавершёнными записями управляет ClipRecovery.
/// </summary>
public static class ClipCleanup
{
    public static void RemoveTraces(ClipItem item, string saveRoot)
    {
        ClipThumbnails.Forget(item);
        RemoveTraces(item.FullPath, saveRoot);
    }

    /// <summary>То же самое для файла, о котором известен только путь (автоочистка).</summary>
    public static void RemoveTraces(string path, string saveRoot)
    {
        try
        {
            Core.Storage.UserFileAccess.Run(() => RemoveEmptyFolder(Path.GetDirectoryName(path), saveRoot));
        }
        catch (Exception ex) { Log.Warn("Library", $"Уборка: {ex.Message}"); }
    }

    /// <summary>
    /// Папка игры, из которой убрали последнюю запись. Корень папки записей не трогаем
    /// никогда — он должен существовать, даже когда в нём пусто.
    /// </summary>
    private static void RemoveEmptyFolder(string? dir, string saveRoot)
    {
        try
        {
            if (dir is null || saveRoot.Length == 0 || !Directory.Exists(dir)) return;

            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(saveRoot));
            string here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

            // Строго ВНУТРИ папки записей: сам корень и всё за его пределами не наше
            if (!here.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;

            if (File.GetAttributes(here).HasFlag(FileAttributes.ReparsePoint) ||
                Directory.EnumerateFileSystemEntries(here).Any()) return;
            Directory.Delete(here);
            Log.Info("Library", $"Убрал пустую папку {Path.GetFileName(here)}");
        }
        catch (Exception ex) { Log.Warn("Library", $"Пустая папка {dir}: {ex.Message}"); }
    }
}
