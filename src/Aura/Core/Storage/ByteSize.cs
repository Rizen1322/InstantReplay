using Aura.Core.Settings;

namespace Aura.Core.Storage;

/// <summary>
/// Человекочитаемый размер файла. Строкой пользуются
/// и UI, и логи, и тесты (тест-проект компилирует этот файл напрямую).
/// </summary>
public static class ByteSize
{
    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.##", Loc.Culture) + Loc.Text(" ГБ", " GB"),
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", Loc.Culture) + Loc.Text(" МБ", " MB"),
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", Loc.Culture) + Loc.Text(" КБ", " KB"),
        _ => bytes + Loc.Text(" Б", " B")
    };
}
