using System.IO;
using System.IO.Compression;
using Aura.Core.SystemIntegration;

namespace InstantReplaySetup;

/// <summary>Keep the previous binaries until all installation steps succeed.</summary>
internal sealed class InstallTransaction : IDisposable
{
    private readonly string _app;
    private readonly string _backup;
    private readonly string _journal;
    private readonly string _suffix;
    private readonly Action<string>? _warn;
    private bool _switching;
    private bool _complete;

    private const string JournalName = ".aura-install-pending";

    public string StagingDirectory { get; }

    public InstallTransaction(string root, Action<string>? warn = null)
    {
        _warn = warn;
        root = Path.GetFullPath(root);
        RejectLinks(root);
        _app = Path.Combine(root, "app");
        RejectLinks(_app);
        _journal = Path.Combine(root, JournalName);
        _suffix = Guid.NewGuid().ToString("N");
        _backup = Path.Combine(root, "app.old-" + _suffix);
        StagingDirectory = Path.Combine(root, "app.new-" + _suffix);
        Directory.CreateDirectory(StagingDirectory);
    }

    internal static bool IsPending(string root) => File.Exists(Path.Combine(root, JournalName));

    /// <summary>
    /// Распаковка не затрагивает действующую установку. Список поставки создаём
    /// до первого файла, чтобы при отмене убрать и новые типы ресурсов, которые
    /// неизвестны ранним версиям Aura.
    /// </summary>
    internal long Stage(Stream payload, InstallOperation operation, Action<int, int> progress)
    {
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        var files = new List<(ZipArchiveEntry Entry, string Target)>();
        string prefix = StagingDirectory + Path.DirectorySeparatorChar;
        foreach (var entry in zip.Entries)
        {
            operation.CheckCancellation();
            string target = Path.GetFullPath(Path.Combine(StagingDirectory, entry.FullName));
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Недопустимый путь в payload.zip: " + entry.FullName);
            if (string.IsNullOrEmpty(entry.Name)) Directory.CreateDirectory(target);
            else files.Add((entry, target));
        }

        InstalledFiles.RecordPackage(StagingDirectory, files.Select(file =>
            Path.GetRelativePath(StagingDirectory, file.Target)));
        int done = 0;
        long bytes = 0;
        foreach (var (entry, target) in files)
        {
            operation.CheckCancellation();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
            bytes = checked(bytes + entry.Length);
            done++;
            if (done % 12 == 0 || done == files.Count) progress(done, files.Count);
        }
        operation.CheckCancellation();
        return bytes;
    }

    /// <summary>
    /// Между двумя переименованиями возможен обрыв питания. Пока журнал не удалён,
    /// прежняя версия нужна для отката. Из журнала берётся только идентификатор,
    /// все пути строятся в каталоге этой установки.
    /// </summary>
    internal static void Recover(string root, Action<string>? warn = null)
    {
        if (!IsPending(root)) return;
        ValidateTargetRoot(root);
        string journal = Path.Combine(root, JournalName);
        if ((File.GetAttributes(journal) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Журнал установки не должен быть ссылкой.");
        string[] fields = File.ReadAllText(journal).Split('|');
        if (fields.Length != 2 || !Guid.TryParseExact(fields[0], "N", out var id) ||
            !bool.TryParse(fields[1], out bool hadPrevious))
            throw new IOException("Журнал установки повреждён. Файлы сохранены в " + root);
        string app = Path.Combine(root, "app");
        string backup = Path.Combine(root, "app.old-" + id.ToString("N"));
        string staging = Path.Combine(root, "app.new-" + id.ToString("N"));
        RejectLinks(app);
        RejectLinks(staging);
        RejectLinks(backup);
        if (hadPrevious && !Directory.Exists(backup) && !Directory.Exists(app))
            throw new IOException("Не найдена прежняя версия Aura. Проверьте папку " + root);
        bool restore = hadPrevious && Directory.Exists(backup);
        if (restore || !hadPrevious)
        {
            if (Directory.Exists(app)) Directory.Move(app, staging);
            if (restore) Directory.Move(backup, app);
        }
        File.Delete(journal);
        TryRemoveFiles(staging, warn);
    }

    internal static List<string> PreviousRoots(string target, IEnumerable<string?> candidates)
    {
        string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Directory.GetParent(full) is null || full.Equals(destination, StringComparison.OrdinalIgnoreCase)) continue;
            string app = Path.Combine(full, "app");
            if (!File.Exists(Path.Combine(app, "Aura.exe")) && !File.Exists(Path.Combine(app, "InstantReplay.exe"))) continue;
            RejectLinks(app);
            var marker = new FileInfo(Path.Combine(full, ".aura-install-root"));
            if (!marker.Exists && !IsLegacyInstallRoot(full)) continue;
            if (marker.Exists && (marker.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Метка установки не должна быть ссылкой: " + marker.FullName);
            if (InstallLocation.IsInside(destination, full) || InstallLocation.IsInside(full, destination))
                throw new IOException("Выберите отдельную папку вне прежней установки Aura:\n" + full);
            if (IsPending(full)) throw new IOException("Сначала завершите установку Aura в папке " + full);
            found.Add(full);
        }
        return [.. found];
    }

    internal static void ValidateTargetRoot(string root)
    {
        root = Path.GetFullPath(root);
        RejectLinks(root);
        if (Path.TrimEndingDirectorySeparator(root).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root)!), StringComparison.OrdinalIgnoreCase) ||
            (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any() &&
             !File.Exists(Path.Combine(root, ".aura-install-root"))))
            throw new InvalidOperationException("Выберите пустую папку или существующую установку Aura.");
    }

    internal static void ValidateUpdateRoot(string root)
    {
        root = Path.GetFullPath(root);
        RejectLinks(root);
        if (!File.Exists(Path.Combine(root, ".aura-install-root")) ||
            !(File.Exists(Path.Combine(root, "app", "Aura.exe")) ||
              File.Exists(Path.Combine(root, "app", "InstantReplay.exe"))))
            throw new InvalidOperationException("Папка обновления не является установкой Aura.");
        RejectLinks(Path.Combine(root, "app"));
    }

    internal static void EnsureMarker(string root)
    {
        string marker = Path.Combine(root, ".aura-install-root");
        if (File.Exists(marker)) return;
        // CreateNew must fail if a file/link appeared after the existence check; never truncate its target.
        using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(file);
        writer.WriteLine("Aura installation root. This marker is required by AuraUninstall.exe.");
    }

    internal static bool IsLegacyInstallRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            root = Path.GetFullPath(root);
            if (!Directory.Exists(root)) return false;
            RejectLinks(root);
            string app = Path.Combine(root, "app");
            if (!Directory.Exists(app)) return false;
            RejectLinks(app);
            if (!File.Exists(Path.Combine(app, "Aura.exe")) &&
                !File.Exists(Path.Combine(app, "InstantReplay.exe")))
                return false;

            foreach (string entry in Directory.EnumerateFileSystemEntries(root))
            {
                string name = Path.GetFileName(entry);
                if (!name.Equals("app", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals(".aura-install-root", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void RejectLinks(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Папка установки не должна проходить через ссылку: " + dir.FullName);
    }

    public void Install()
    {
        if (!File.Exists(Path.Combine(StagingDirectory, "Aura.exe")) ||
            !File.Exists(Path.Combine(StagingDirectory, "AuraUninstall.exe")))
            throw new InvalidDataException("В поставке нет Aura.exe или AuraUninstall.exe.");
        bool hadPrevious = Directory.Exists(_app);
        if (hadPrevious) InstalledFiles.Inspect(_app);
        string temporary = _journal + "." + _suffix;
        using (var journal = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            journal.Write(System.Text.Encoding.ASCII.GetBytes($"{_suffix}|{hadPrevious}"));
            journal.Flush(flushToDisk: true);
        }
        File.Move(temporary, _journal, overwrite: false);
        _switching = true;
        if (hadPrevious) Directory.Move(_app, _backup);
        Directory.Move(StagingDirectory, _app);
    }

    public void Complete()
    {
        File.Delete(_journal);
        _complete = true;
        // A locked old binary may remain; it must not invalidate a successful install.
        TryRemoveFiles(_backup, _warn);
    }

    public void Dispose()
    {
        if (!_complete && _switching)
        {
            try { Recover(Path.GetDirectoryName(_app)!, _warn); }
            catch (Exception ex)
            {
                throw new IOException("Откат не завершён. Повторите установку в той же папке. Журнал: " + _journal, ex);
            }
        }
        else TryRemoveFiles(StagingDirectory, _warn);
    }

    private static void TryRemoveFiles(string directory, Action<string>? warn)
    {
        try { InstalledFiles.Inspect(directory).Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke($"Сохранены оставшиеся файлы в папке {directory}\n{ex.Message}");
        }
    }
}
