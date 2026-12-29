using Aura.Core.Saving.Mp4;
using Aura.Core.Storage;

namespace Aura.Core.Library;

internal static class ClipRecovery
{
    internal sealed record Candidate(string Path, long Bytes, DateTime Updated);

    // Не следуем за junction, не трогаем открытый файл записи или чужую загрузку.
    internal static List<Candidate> Find(string root)
    {
        var result = new List<Candidate>();
        if (!Directory.Exists(root)) return result;
        bool ownFolder = Path.GetFileName(Path.TrimEndingDirectorySeparator(root))
            .Equals("Aura", StringComparison.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (string path in Directory.EnumerateFiles(root, "*.mp4.part", options))
        {
            try
            {
                if (Inspect(path, ownFolder) is { } candidate) result.Add(candidate);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logging.Log.Info("Recovery", "Пропущен занятый или недоступный файл: " + ex.Message);
            }
        }
        return result;
    }

    internal static Candidate? Inspect(string path, bool explicitlySelected = true)
    {
        if (!path.EndsWith(".mp4.part", StringComparison.OrdinalIgnoreCase)) return null;
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        if (file.Length <= 0 || !explicitlySelected && !Mp4Defragment.LooksLikeRecording(file)) return null;
        return new Candidate(file.Name, file.Length, File.GetLastWriteTimeUtc(file.Name));
    }

    internal static T AsUser<T>(Func<T> action)
    {
        T value = default!;
        UserFileAccess.Run(() => value = action());
        return value;
    }

    internal static string? Restore(Candidate item) =>
        Mp4Defragment.RecoverCopy(item.Path, item.Bytes, item.Updated);
}
