namespace Aura.Core.Storage;

/// <summary>Файл в папке записей. IsClip — видео (.mp4); остальное — скриншоты.</summary>
public sealed record ClipFile(string Path, long SizeBytes, DateTime CreatedUtc, bool IsClip);

/// <summary>
/// Индекс папки записей в памяти.
///
/// Зачем: раньше и статистика, и автоочистка перед КАЖДЫМ сохранением обходили папку
/// рекурсивно с FileInfo на каждый файл. На большой коллекции это заметная пауза ровно
/// в тот момент, когда идёт запись клипа (в логах — предупреждения «проверка места
/// заняла N мс»). Теперь обход делается в фоне, а горячий путь работает с индексом:
/// сложение готовых чисел и удаление самых старых.
///
/// Класс намеренно не знает ни про настройки, ни про UI — его можно тестировать.
/// </summary>
public sealed class ClipIndex
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ClipFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private long _totalBytes;
    private int _clipCount;

    /// <summary>Папка, по которой собран индекс ("" — индекс ещё не собирали).</summary>
    private string _root = "";
    private DateTime _builtUtc = DateTime.MinValue;
    private sealed record PendingScan(string Root, Dictionary<string, ClipFile?> Changes);
    private PendingScan? _scan;
    public string Root { get { lock (_sync) return _root; } }
    public DateTime BuiltUtc { get { lock (_sync) return _builtUtc; } }
    public bool IsBuilt => BuiltUtc != DateTime.MinValue;

    public long TotalBytes { get { lock (_sync) return _totalBytes; } }
    public int Count { get { lock (_sync) return _files.Count; } }
    /// <summary>Сколько именно видеоклипов (для статистики на вкладке «Хранилище»).</summary>
    public int ClipCount { get { lock (_sync) return _clipCount; } }

    public bool MatchesRoot(string root)
    {
        lock (_sync) return _root.Length > 0 && string.Equals(_root, Normalize(root), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ContainsPath(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
        string parent = Normalize(root);
        string prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return Normalize(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal (long TotalBytes, int ClipCount) TotalsFor(string root)
    {
        lock (_sync) return MatchesRoot(root) ? (_totalBytes, _clipCount) : default;
    }

    /// <summary>Обход папки. Чистая функция — вызывать из фонового потока.</summary>
    public static List<ClipFile> Enumerate(string root)
    {
        var result = new List<ClipFile>();
        if (!Directory.Exists(root)) return result;

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false };
        foreach (var path in Directory.EnumerateFiles(root, "*", options))
        {
            var file = Describe(path);
            if (file is not null) result.Add(file);
        }
        return result;
    }

    /// <summary>Готовая запись или скриншот, не промежуточный файл экспорта.</summary>
    internal static bool IsLibraryFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path.AsSpan());
        if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);

        var stem = System.IO.Path.GetFileNameWithoutExtension(path.AsSpan());
        return !FileNaming.IsWorkingMp4Stem(stem);
    }

    /// <summary>Описать файл, если он относится к записям. null — чужой файл или файл исчез.</summary>
    public static ClipFile? Describe(string path)
    {
        if (!IsLibraryFile(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            // LastWriteTime, а не CreationTime: при копировании коллекции на другой
            // диск дата создания становится датой копирования, и «самый старый клип»
            // определялся бы неверно.
            return new ClipFile(info.FullName, info.Length, info.LastWriteTimeUtc,
                                path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    public void Rebuild(string root) => RebuildFrom(root, Enumerate);

    internal void RebuildFrom(string root, Func<string, List<ClipFile>> enumerate)
    {
        // Перечисление может идти долго. Во время него продолжаем принимать
        // изменения и запоминаем последнее действие по каждому пути.
        var scan = new PendingScan(Normalize(root), new(StringComparer.OrdinalIgnoreCase));
        lock (_sync) _scan = scan;
        List<ClipFile> files;
        try { files = enumerate(root); }
        catch
        {
            lock (_sync) if (ReferenceEquals(_scan, scan)) _scan = null;
            throw;
        }
        lock (_sync)
        {
            if (!ReferenceEquals(_scan, scan)) return;
            _scan = null;
            _files.Clear();
            _totalBytes = 0;
            _clipCount = 0;
            _root = scan.Root;
            foreach (var f in files)
                if (!scan.Changes.ContainsKey(Normalize(f.Path))) AddLocked(f);
            foreach (var file in scan.Changes.Values)
                if (file is not null) AddLocked(file);
            _builtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Добавить (или обновить) файл — после сохранения клипа/скриншота.</summary>
    public void Add(string path)
    {
        var file = Describe(path);
        if (file is null) return;
        Add(file);
    }

    public void Add(ClipFile file)
    {
        if (!IsLibraryFile(file.Path)) return;
        lock (_sync)
        {
            if (_scan is { } scan && ContainsPath(scan.Root, file.Path)) scan.Changes[Normalize(file.Path)] = file;
            if (_root.Length == 0 ? _scan == null : ContainsPath(_root, file.Path)) AddLocked(file);
        }
    }

    private void AddLocked(ClipFile file)
    {
        // Ключ — всегда нормализованный путь: «папка/файл.mp4» и «папка\файл.mp4»
        // (и прочие написания того же файла) должны давать одну запись, иначе
        // повторное добавление удвоило бы и объём, и число клипов.
        string key = Normalize(file.Path);
        if (_files.TryGetValue(key, out var existing))
        {
            _totalBytes -= existing.SizeBytes;
            if (existing.IsClip) _clipCount--;
        }
        _files[key] = file;
        _totalBytes += file.SizeBytes;
        if (file.IsClip) _clipCount++;
    }

    public void Remove(string path)
    {
        // Ключ — всегда нормализованный путь: «папка/файл.mp4» и «папка\файл.mp4»
        // должны находить одну и ту же запись.
        string key = Normalize(path);
        lock (_sync)
        {
            if (_scan is { } scan && ContainsPath(scan.Root, key)) scan.Changes[key] = null;
            if (!_files.Remove(key, out var existing)) return;
            _totalBytes -= existing.SizeBytes;
            if (existing.IsClip) _clipCount--;
        }
    }

    internal ClipFile[] SnapshotFor(string root)
    {
        lock (_sync) return MatchesRoot(root) ? _files.Values.ToArray() : [];
    }

    internal bool HasSize(string path, long? size)
    {
        string key = Normalize(path);
        lock (_sync)
            return _files.TryGetValue(key, out var file) ? file.SizeBytes == size : size is null;
    }

    public void Rename(string from, string to)
    {
        Remove(from);
        Add(to);
    }

    /// <summary>Снимок индекса, самые старые первыми — порядок автоочистки.</summary>
    public List<ClipFile> OldestFirst()
    {
        lock (_sync)
        {
            var list = new List<ClipFile>(_files.Values);
            list.Sort((a, b) => a.CreatedUtc.CompareTo(b.CreatedUtc));
            return list;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _files.Clear();
            _totalBytes = 0;
            _clipCount = 0;
            _scan = null;
            _root = "";
            _builtUtc = DateTime.MinValue;
        }
    }

    private static string Normalize(string path)
    {
        try { return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)); }
        catch { return path; }
    }
}
