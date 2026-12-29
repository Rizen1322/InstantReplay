using System.Globalization;

namespace Aura.Core.Capture;

/// <summary>Общая нумерация для экрана и области. Готовый PNG появляется в папке целиком.</summary>
internal static class ScreenshotFiles
{
    private const string Prefix = "Screenshot_";

    public static async Task<string> SaveAsync(string folder, Func<Stream, Task> encode)
    {
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, $".aura-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (stream)
            {
                await encode(stream).ConfigureAwait(false);
                if (stream.Length == 0) throw new InvalidDataException("Пустой PNG.");
                await stream.FlushAsync().ConfigureAwait(false);
            }

            // Список даёт лишь начальный номер. Между перечислением и Move другой
            // снимок или внешняя программа могут успеть занять любое имя.
            long number = FindNextNumber(folder);
            while (true)
            {
                string path = Path.Combine(folder, $"{Prefix}{number}.png");
                try
                {
                    File.Move(temporary, path, overwrite: false);
                    return path;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException &&
                                           (File.Exists(path) || Directory.Exists(path)))
                {
                    number = number == long.MaxValue ? 1 : number + 1;
                }
            }
        }
        catch (Exception failure)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Снимок не сохранён. Не удалось удалить временный файл:\n" + temporary,
                    new AggregateException(failure, cleanup));
            }
            throw;
        }
    }

    private static long FindNextNumber(string folder)
    {
        long highest = 0;
        foreach (string file in Directory.EnumerateFiles(folder, Prefix + "*.png"))
        {
            var name = Path.GetFileNameWithoutExtension(file.AsSpan());
            if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(name[Prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out long index) &&
                index > highest)
                highest = index;
        }
        return highest == long.MaxValue ? 1 : highest + 1;
    }
}
