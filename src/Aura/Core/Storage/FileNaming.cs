namespace Aura.Core.Storage;

/// <summary>
/// Имя и путь файла записи по шаблону из настроек.
/// Плейсхолдеры: {game} {date} {time} {preset}.
///
/// Вынесено из движка отдельной чистой функцией: это логика, которую легко сломать
/// незаметно (запрещённый символ в имени игры, коллизия имён при двух сохранениях
/// в одну секунду), и её проверяют тесты.
/// </summary>
public static class FileNaming
{
    public const string DefaultTemplate = "{game} {date} - {time}";
    private const int ComponentLimit = 255;
    private const string PartialSuffix = ".part";
    private const int MaxRecordingStem = ComponentLimit - 9; // .mp4.part

    // Быстрая склейка пишет набор .cutN.mp4, экспорт — .part.mp4.
    // Одинаковое правило для списка, переименования и генерации имён.
    internal static bool IsWorkingMp4Stem(ReadOnlySpan<char> stem)
    {
        if (stem.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase)) return true;
        int end = stem.Length;
        while (end > 0 && char.IsAsciiDigit(stem[end - 1])) end--;
        return end < stem.Length && stem[..end].EndsWith(".cut", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDevice(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
               (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                     stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                "123456789¹²³".Contains(stem[3]));
    }

    internal static bool IsValidStem(string name, string extension) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= ComponentLimit - extension.Length &&
        name[^1] is not ('.' or ' ') && !char.IsHighSurrogate(name[^1]) &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !IsDevice(name) &&
        (!extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || !IsWorkingMp4Stem(name));

    private static string Fit(string name, int limit)
    {
        if (name.Length > limit) name = name[..limit];
        if (name.Length > 0 && char.IsHighSurrogate(name[^1])) name = name[..^1];
        return name.TrimEnd('.', ' ');
    }

    private static string SafeComponent(string value, int limit, string fallback, bool mp4)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
        string name = Fit(value.Trim(), limit);
        if (name.Length == 0) name = Fit(fallback, limit);
        if (IsDevice(name)) name = Fit("_" + name, limit);
        if (mp4 && IsWorkingMp4Stem(name)) name = Fit(name, limit - 1) + "_";
        return name;
    }

    internal static string GameFolder(string game) => SafeComponent(game, 100, "Desktop", mp4: false);

    /// <summary>Имя файла без расширения. Запрещённые символы заменяются на «_».</summary>
    public static string BuildName(string? template, string game, DateTime now, string preset, string fallbackPrefix)
    {
        string name = (string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template)
            .Replace("{game}", game, StringComparison.OrdinalIgnoreCase)
            .Replace("{date}", now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", now.ToString("HH-mm-ss"), StringComparison.OrdinalIgnoreCase)
            .Replace("{preset}", preset, StringComparison.OrdinalIgnoreCase);
        if (name.Trim().TrimEnd('.', ' ').Length == 0) name = $"{fallbackPrefix}_{now:yyyy-MM-dd_HH-mm-ss}";
        return SafeComponent(name, MaxRecordingStem, "replay", mp4: true);
    }

    /// <summary>
    /// Полный путь с учётом раскладки по папкам игр и уникальности имени.
    /// exists — проверка существования файла (в тестах подменяется).
    /// </summary>
    public static string BuildPath(string root, bool groupByGame, string? template, string game,
                                   DateTime now, string preset, string fallbackPrefix,
                                   Func<string, bool>? exists = null)
    {
        string name = BuildName(template, game, now, preset, fallbackPrefix);
        string dir = groupByGame ? Path.Combine(root, GameFolder(game)) : root;

        string path = Path.Combine(dir, name + ".mp4");
        return NextAvailablePath(path, exists);
    }

    /// <summary>
    /// Следующее свободное имя. Учитывается и соседний .part: финализирующийся
    /// writer уже занял логическое имя, хотя итогового MP4 пока ещё нет.
    /// </summary>
    internal static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    internal static bool IsTaken(string path) => Exists(path) || Exists(path + PartialSuffix);

    public static string NextAvailablePath(string desiredPath, Func<string, bool>? exists = null, string suffix = "")
    {
        exists ??= Exists;
        string dir = Path.GetDirectoryName(desiredPath) ?? "";
        string name = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        bool mp4 = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        int limit = ComponentLimit - PartialSuffix.Length - ext.Length - suffix.Length;
        if (limit < 1 || suffix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Недопустимый суффикс или расширение файла", nameof(desiredPath));
        for (int i = 1; ; i = checked(i + 1))
        {
            string number = i == 1 ? "" : $" ({i})";
            int space = limit - number.Length;
            if (space < 1) throw new PathTooLongException();
            string stem = SafeComponent(name, space, "replay", mp4);
            string path = Path.Combine(dir, stem + suffix + number + ext);
            if (!exists(path) && !exists(path + PartialSuffix)) return path;
        }
    }
}
