using System.IO;

namespace InstantReplaySetup;

/// <summary>
/// В старых установках каталог app мог содержать и записи. Сначала целиком
/// проверяем дерево, затем удаляем только проверенные файлы. Содержимое списка
/// поставки используется для сравнения имён, пути для удаления берём с диска.
/// </summary>
internal sealed class InstalledFiles
{
    private const string Inventory = ".aura-package-files";
    private readonly List<string> _files = [];
    private readonly List<string> _directories = [];

    public static void RecordPackage(string app, IEnumerable<string> archiveEntries)
    {
        using var output = new FileStream(Path.Combine(app, Inventory), FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(output);
        foreach (string entry in archiveEntries)
            writer.WriteLine(entry.Replace('\\', '/'));
    }

    public static InstalledFiles Inspect(string app)
    {
        var result = new InstalledFiles();
        var root = new DirectoryInfo(app);
        try { _ = File.GetAttributes(root.FullName); }
        catch (FileNotFoundException) { return result; }
        catch (DirectoryNotFoundException) { return result; }
        RejectLink(root);
        var inventory = new FileInfo(Path.Combine(root.FullName, Inventory));
        HashSet<string>? package = null;
        if (inventory.Exists)
        {
            RejectLink(inventory);
            package = new HashSet<string>(File.ReadLines(inventory.FullName), StringComparer.OrdinalIgnoreCase);
        }

        void Visit(DirectoryInfo directory)
        {
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                RejectLink(item);
                if (item is DirectoryInfo subdirectory)
                {
                    Visit(subdirectory);
                    continue;
                }
                string path = Path.GetRelativePath(root.FullName, item.FullName).Replace('\\', '/');
                if (path.Equals(Inventory, StringComparison.OrdinalIgnoreCase)) continue;
                // VLC создаёт кэш модулей при первом запуске.
                if (!path.Equals("libvlc/win-x64/plugins/plugins.dat", StringComparison.OrdinalIgnoreCase) &&
                    !(package?.Contains(path) ?? IsLegacyPackageFile(path)))
                    throw new IOException("В папке программы есть посторонний файл:\n" + item.FullName +
                        "\n\nПеренесите свои файлы из папки app, выберите другую папку сохранения в Aura и повторите.");
                result._files.Add(item.FullName);
            }
            result._directories.Add(directory.FullName);
        }
        Visit(root);
        if (package is not null) result._files.Add(inventory.FullName);
        return result;
    }

    private static void RejectLink(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Перенесите ссылку из папки приложения и повторите: " + item.FullName);
    }

    // До появления локального списка расширение файла ничего не говорит о владельце.
    // Снимок имён старой поставки общий для обновления и деинсталляции. Неизвестный
    // компонент останавливает замену до любых удалений, даже в подпапках VLC.
    private static readonly Lazy<HashSet<string>> LegacyFiles = new(ReadLegacyFiles);

    internal static bool IsLegacyPackageFile(string relativePath) => LegacyFiles.Value.Contains(relativePath);

    private static HashSet<string> ReadLegacyFiles()
    {
        using var stream = typeof(InstalledFiles).Assembly.GetManifestResourceStream("InstantReplaySetup.LegacyPackageFiles.txt")
            ?? throw new IOException("Отсутствует список файлов старой версии Aura.");
        using var reader = new StreamReader(stream);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && !line.StartsWith('#')) files.Add(line);
        return files;
    }

    public void Delete(string? runningUninstaller = null)
    {
        string? busyDirectory = Path.GetDirectoryName(runningUninstaller);
        foreach (string file in _files)
            if (!file.Equals(runningUninstaller, StringComparison.OrdinalIgnoreCase)) File.Delete(file);
        // Новые файлы, появившиеся после Inspect, остаются на месте.
        foreach (string directory in _directories)
            if (!directory.Equals(busyDirectory, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(directory, recursive: false);
    }

    internal void EnsureDeletable(string? runningUninstaller, params string[] additional)
    {
        foreach (string file in _files.Concat(additional))
        {
            if (file.Equals(runningUninstaller, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if ((File.GetAttributes(file) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                    throw new UnauthorizedAccessException("Файл доступен только для чтения или является ссылкой.");
                using var probe = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException("Закройте приложение, использующее файл, и повторите удаление:\n" + file, ex);
            }
        }
    }
}
