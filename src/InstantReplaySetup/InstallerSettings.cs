using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aura.Core.SystemIntegration;

namespace InstantReplaySetup;

internal static class InstallerSettings
{
    private static readonly string[] ProfileFiles = ["settings.json", "settings.json.bak"];

    // Сначала подготавливаем обе копии. Если старый профиль временно занят,
    // установка должна остановиться до создания нового файла с автозапуском.
    internal static void MigrateFromInstantReplay(string local, Action<string> log)
    {
        string source = Path.Combine(local, "InstantReplay");
        string destination = Path.Combine(local, "Aura");
        try
        {
            if (ProfileFiles.Any(name => Exists(Path.Combine(destination, name))) || !Exists(source))
                return;
            Directory.CreateDirectory(destination);
            CopyProfile(source, destination, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Не удалось перенести настройки InstantReplay. Закройте программы, " +
                $"использующие профиль, и повторите установку.\n{ex.Message}", ex);
        }

        CopyExtras(source, destination);
        CopyExtras(Path.Combine(source, "thumbs"), Path.Combine(destination, "thumbs"));

        void CopyExtras(string from, string to)
        {
            try
            {
                if (!Directory.Exists(from)) return;
                Directory.CreateDirectory(to);
                foreach (string file in Directory.EnumerateFiles(from))
                {
                    string name = Path.GetFileName(file);
                    if (ProfileFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    string target = Path.Combine(to, name);
                    if (File.Exists(target)) continue;
                    try { File.Copy(file, target, overwrite: false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log($"Не удалось перенести {file}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"Не удалось перенести файлы из {from}: {ex.Message}");
            }
        }
    }

    private static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static void CopyProfile(string source, string destination, Action<string> log)
    {
        var staged = new List<(string Temporary, string Target)>();
        try
        {
            foreach (string name in ProfileFiles)
            {
                string path = Path.Combine(source, name);
                if (!Exists(path)) continue;
                string target = Path.Combine(destination, name);
                string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using var input = File.OpenRead(path);
                using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                staged.Add((temporary, target));
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            foreach (var (temporary, target) in staged) File.Move(temporary, target, overwrite: false);
        }
        finally
        {
            foreach (var (temporary, _) in staged)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log($"Не удалось убрать временный файл настроек {temporary}: {ex.Message}");
                }
            }
        }
    }

    internal static bool? PreviousAutostart(string local, Action<string>? log = null)
    {
        foreach (var profile in new[] { "Aura", "InstantReplay" })
        {
            var settings = ReadPreferred(Path.Combine(local, profile), log, out bool exists);
            if (!exists) continue;
            return settings?["AutoStartWithWindows"] is JsonValue value &&
                value.TryGetValue<bool>(out bool enabled) ? enabled : null;
        }
        return null;
    }

    // Отсутствие профиля при первой установке нормально. Ошибку доступа или
    // повреждение файла отличаем от его отсутствия, чтобы не подставить вместо
    // текущего профиля устаревшие параметры из InstantReplay.
    private static JsonObject? ReadPreferred(string directory, Action<string>? log, out bool exists)
    {
        exists = false;
        foreach (string file in ProfileFiles)
        {
            string path = Path.Combine(directory, file);
            try
            {
                JsonObject settings = ReadObject(path);
                exists = true;
                return settings;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                exists = true;
                log?.Invoke($"Не удалось прочитать профиль {path}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// Даже пустая папка для записи внутри app пропадёт после замены версии.
    /// Проверка только читает профиль. Если он недоступен, файлы на диске
    /// дополнительно защищены независимой проверкой состава поставки.
    /// </summary>
    internal static void CheckStorageFolders(string directory, IEnumerable<string> roots, Action<string>? log = null)
    {
        var settings = ReadPreferred(directory, log, out _);
        if (settings is null) return;

        foreach (string name in new[] { "SaveRootPath", "ScreenshotFolder" })
        {
            if (settings[name] is not JsonValue value || !value.TryGetValue<string>(out string? path) ||
                string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            foreach (string root in roots)
            {
                bool inside;
                try { inside = InstallLocation.IsProgramFolder(path, Path.Combine(root, "app"), includeOtherInstalls: false); }
                catch (ArgumentException ex)
                {
                    log?.Invoke($"Некорректный путь в настройке {name}: {ex.Message}");
                    break;
                }
                if (inside)
                    throw new IOException("Папка сохранения находится внутри заменяемой папки программы:\n" + path +
                        "\n\nПеренесите файлы и выберите другую папку в настройках Aura, затем повторите.");
            }
        }
    }

    /// <summary>
    /// null означает обновление. Существующий профиль при нём целиком в ведении Aura.
    /// Для интерактивной установки не затираем резервную копию и не исправляем
    /// повреждённый профиль сами. При ошибке пользователь увидит предупреждение.
    /// </summary>
    internal static void ApplyAutostart(string directory, bool? choice, Action<bool>? configure = null)
    {
        if (choice is not bool enabled) return;
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "settings.json");
        bool existing = true;
        JsonObject settings;
        try { settings = ReadObject(file); }
        catch (FileNotFoundException)
        {
            existing = false;
            try { settings = ReadObject(file + ".bak"); }
            catch (FileNotFoundException) { settings = new JsonObject(); }
        }

        settings["AutoStartWithWindows"] = enabled;
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                using (var json = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
                    settings.WriteTo(json);
                output.Flush(flushToDisk: true);
            }
            if (existing) File.Replace(temporary, file, destinationBackupFileName: null);
            else File.Move(temporary, file, overwrite: false);
        }
        catch (Exception failure)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Не удалось убрать временный файл настроек: " + temporary,
                    new AggregateException(failure, cleanup));
            }
            throw;
        }
        configure?.Invoke(enabled);
    }

    private static JsonObject ReadObject(string path)
    {
        JsonObject settings = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new JsonException("Ожидался объект настроек.");
        // JsonObject откладывает построение индекса имён до первого обращения.
        // Дубли в JSON должны приводить к тому же откату, что и ошибка разбора.
        try { _ = settings.Count; }
        catch (ArgumentException ex) { throw new JsonException("Повторяющиеся поля настроек.", ex); }
        return settings;
    }
}
