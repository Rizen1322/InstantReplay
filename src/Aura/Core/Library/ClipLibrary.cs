using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using Aura.Core.Logging;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Core.Library;

/// <summary>
/// Один файл библиотеки записей: клип (.mp4) или скриншот (.png/.jpg).
///
/// Свойства, которые догружаются в фоне (миниатюра, длительность, разрешение),
/// поднимают PropertyChanged — карточка в сетке дорисовывается сама, без пересборки
/// списка: пересборка сбрасывала бы позицию прокрутки при каждой загруженной
/// миниатюре.
/// </summary>
public sealed class ClipItem : INotifyPropertyChanged
{
    internal static readonly ClipProtection Protected = new(Path.Combine(SettingsManager.Dir, "protected-clips.txt"));
    private ClipProtection.Status Protection
    {
        get
        {
            try { return Protected.GetStatus(FullPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Library", $"Защита недоступна: {ex.Message}");
                return ClipProtection.Status.ConfirmIdentity;
            }
        }
    }
    public bool IsProtected => Protection != ClipProtection.Status.None;
    internal bool NeedsProtectionConfirmation => Protection == ClipProtection.Status.ConfirmIdentity;
    public string ProtectionLabel => Protection switch
    {
        ClipProtection.Status.ConfirmIdentity => Loc.Text("Уточнить защиту…", "Confirm protection…"),
        ClipProtection.Status.Protected => Loc.Text("Снять защиту", "Remove protection"),
        _ => Loc.Text("Защитить от удаления", "Protect from deletion")
    };

    public void ToggleProtection()
    {
        Protected.Set(FullPath, Protection != ClipProtection.Status.Protected);
        Raise(nameof(IsProtected));
        Raise(nameof(ProtectionLabel));
    }

    public ClipItem(string path, string root) : this(new FileInfo(path), root) { }

    internal ClipItem(FileInfo file, string root)
        : this(new ClipFile(file.FullName, file.Length, file.LastWriteTimeUtc,
            file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)), root) { }

    internal ClipItem(ClipFile file, string root)
    {
        string path = FullPath = file.Path;
        SizeBytes = file.SizeBytes;
        Created = file.CreatedUtc.ToLocalTime();
        Title = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        IsScreenshot = ext is ".png" or ".jpg" or ".jpeg";
        IsGif = ext == ".gif";

        // Игра = имя папки, в которой лежит файл (раскладка Videos\Aura\<Игра>\).
        // Файл прямо в корне — значит раскладка по играм была выключена.
        // Подпись «без папки» — не данные, а то, что видит человек: она идёт через
        // Loc, иначе в английском интерфейсе торчало бы русское «Без папки».
        string? dir = Path.GetDirectoryName(path);
        _folder = dir is null || PathsEqual(dir, root) ? null : Path.GetFileName(dir);
    }

    /// <summary>
    /// Культура дат на карточке — по языку интерфейса, а не по системе: в английском
    /// интерфейсе «14 июл.» выглядел бы чужим. Lang читается на каждый вызов, так что
    /// вычисляемые свойства отдают дату на актуальном языке; уже нарисованные
    /// карточки перечитают их при следующей перезагрузке списка.
    /// </summary>
    private static System.Globalization.CultureInfo DateCulture => Loc.Culture;

    private static bool PathsEqual(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        StringComparison.OrdinalIgnoreCase);

    public string FullPath { get; }
    public string FileName => Path.GetFileName(FullPath);
    public string Title { get; }
    private readonly string? _folder;
    public string Game => _folder ?? Loc.T("no_folder");
    public DateTime Created { get; }
    public long SizeBytes { get; }
    public bool IsScreenshot { get; }
    public bool IsGif { get; }

    public string SizeText => ByteSize.Format(SizeBytes);
    public string Subtitle => $"{Game} · {Created:HH:mm} · {SizeText}";

    /// <summary>Время на карточке: сегодняшние — часы, остальные — дата.</summary>
    public string CardTime => Created.Date == DateTime.Today ? Created.ToString("HH:mm")
        : Created.Date == DateTime.Today.AddDays(-1) ? Loc.T("yesterday")
        : Created.ToString("d MMM", DateCulture).TrimEnd('.');

    /// <summary>Вторая строка карточки: размер и разрешение, у скриншота и GIF — пометка.</summary>
    public string CardDetail => IsScreenshot
        ? $"{Loc.T("screenshot")}, {SizeText}"
        : IsGif
            ? (Resolution is { Length: > 0 } gifRes ? $"GIF, {SizeText}, {gifRes}" : $"GIF, {SizeText}")
            : Resolution is { Length: > 0 } res ? $"{SizeText}, {res}" : SizeText;
    public string PlaceholderGlyph => IsScreenshot ? "\uE722" : "\uE714";

    /// <summary>Строка для шапки просмотра: всё, что известно о файле.</summary>
    public string FullInfo
    {
        get
        {
            var parts = new List<string> { Game, Created.ToString("dd MMMM yyyy, HH:mm", DateCulture), SizeText };
            if (Duration is TimeSpan d) parts.Add(FormatDuration(d));
            if (Resolution is { Length: > 0 } r) parts.Add(r);
            if (IsScreenshot) parts.Add(Loc.T("screenshot_note"));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// Выделена ли карточка. Живёт в модели, а не в списке страницы, потому что
    /// карточки перерисовываются при смене фильтра и сортировки — привязка сама
    /// возвращает подсветку тем же файлам.
    /// </summary>
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected == value) return; _isSelected = value; Raise(nameof(IsSelected)); }
    }

    // ---------- Догружается в фоне ----------

    private ImageSource? _thumbnail;
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; Raise(nameof(Thumbnail)); }
    }

    private TimeSpan? _duration;
    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            _duration = value;
            Raise(nameof(Duration)); Raise(nameof(DurationText));
            Raise(nameof(DurationVisibility)); Raise(nameof(FullInfo));
        }
    }

    private string? _resolution;
    public string? Resolution
    {
        get => _resolution;
        set { _resolution = value; Raise(nameof(Resolution)); Raise(nameof(FullInfo)); Raise(nameof(CardDetail)); }
    }

    /// <summary>Миниатюру запрашиваем один раз на файл, даже если карточка переиспользована.</summary>
    internal bool ThumbRequested { get; set; }

    /// <summary>
    /// Плашка формата у снимка — настоящее расширение файла. Раньше здесь была
    /// зашита строка «PNG», и у .jpg/.jpeg карточка врала о формате.
    /// </summary>
    private string Badge => Path.GetExtension(FullPath).TrimStart('.').ToUpperInvariant();

    public string DurationText => IsScreenshot || IsGif ? Badge
        : Duration is TimeSpan d ? FormatDuration(d) : "";

    public Visibility DurationVisibility =>
        DurationText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Кружок Play и видео-пункты меню — только у видеоклипов (.mp4).</summary>
    public Visibility PlayVisibility => IsScreenshot || IsGif ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Пункт «Копировать файл» — у видео и GIF.</summary>
    public Visibility CopyFileVisibility => IsScreenshot ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Пункты меню, которые есть только у скриншотов (копирование картинки).</summary>
    public Visibility ScreenshotVisibility => IsScreenshot ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Плашка «новое» у свежих записей — сразу видно, что только что сохранилось.</summary>
    private bool _isNew;
    public bool IsNew
    {
        get => _isNew;
        set { _isNew = value; Raise(nameof(IsNew)); Raise(nameof(NewVisibility)); }
    }
    public Visibility NewVisibility => IsNew ? Visibility.Visible : Visibility.Collapsed;

    public static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss") : d.ToString(@"m\:ss");

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Группа карточек с заголовком («Сегодня», «Вчера», «14 июля»).</summary>
public sealed class ClipGroup(string title, List<ClipItem> items)
{
    public string Title { get; } = title;
    public List<ClipItem> Items { get; } = items;

    public string Subtitle
    {
        get
        {
            long bytes = 0;
            foreach (var i in Items) bytes += i.SizeBytes;
            return $"{Items.Count} · {ByteSize.Format(bytes)}";
        }
    }
}

/// <summary>Чтение папки записей: список файлов, группировка по датам, служебные операции.</summary>
public static class ClipLibrary
{
    /// <summary>
    /// Все записи и скриншоты в папке (рекурсивно), новые первыми.
    /// Вызывать из фонового потока: на большой коллекции это тысячи FileInfo.
    /// </summary>
    public static List<ClipItem> Scan(string root) => Scan(root, out _);

    private static List<ClipItem> Scan(string root, out bool complete, string? nested = null)
    {
        complete = true;
        var list = new List<ClipItem>();
        try
        {
            if (!Directory.Exists(root)) { complete = false; return list; }
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false };
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
            {
                if (!ClipIndex.IsLibraryFile(file.FullName)) continue;
                // Файл может исчезнуть между перечислением и FileInfo (автоочистка) —
                // это не повод ронять весь список.
                try { list.Add(new ClipItem(file, nested is not null && IsInside(file.FullName, nested) ? nested : root)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    complete = false;
                    Log.Info("Library", "Пропущен недоступный файл: " + ex.Message);
                }
            }
        }
        catch (Exception ex) { complete = false; Log.Warn("Library", $"Сканирование {root}: {ex.Message}"); }

        list.Sort((a, b) => b.Created.CompareTo(a.Created));
        return list;
    }

    /// <summary>
    /// Записи и скриншоты одним списком: видео и снимки хранятся в разных папках,
    /// но в «Клипах» человек ищет их вместе — по дате, а не по типу файла.
    ///
    /// Вложенную папку скриншотов вторым проходом не обходим: иначе каждый снимок
    /// попал бы в список дважды.
    /// </summary>
    public static List<ClipItem> ScanAll(string videoRoot, string? screenshotRoot) => ScanAll(videoRoot, screenshotRoot, out _);

    public static List<ClipItem> ScanAll(string videoRoot, string? screenshotRoot, out bool complete)
    {
        if (string.IsNullOrWhiteSpace(screenshotRoot)) return Scan(videoRoot, out complete);
        if (IsInside(screenshotRoot, videoRoot)) return Scan(videoRoot, out complete, screenshotRoot);
        if (IsInside(videoRoot, screenshotRoot)) return Scan(screenshotRoot, out complete, videoRoot);
        var list = Scan(videoRoot, out complete);

        list.AddRange(Scan(screenshotRoot, out bool shotsComplete));
        complete &= shotsComplete;
        list.Sort((a, b) => b.Created.CompareTo(a.Created));
        return list;
    }

    internal static string? RootFor(string path, string videos, string? shots)
    {
        bool video = IsInside(path, videos);
        if (string.IsNullOrWhiteSpace(shots) || !IsInside(path, shots)) return video ? videos : null;
        return video && IsInside(videos, shots) ? videos : shots;
    }

    internal static List<ClipItem> Merge(IEnumerable<ClipItem> previous, IEnumerable<ClipItem> scanned,
        IEnumerable<ClipItem> added)
    {
        var byPath = new Dictionary<string, ClipItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in previous) byPath[item.FullPath] = item;
        var result = new Dictionary<string, ClipItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in scanned.Concat(added))
        {
            if (byPath.TryGetValue(item.FullPath, out var old) && old.Created == item.Created &&
                old.SizeBytes == item.SizeBytes && old.Game == item.Game)
            {
                old.Duration ??= item.Duration;
                old.Resolution ??= item.Resolution;
                result[item.FullPath] = old;
            }
            else result[item.FullPath] = item;
        }
        return result.Values.OrderByDescending(c => c.Created).ToList();
    }

    internal static async Task FillFilterMetadataAsync(IEnumerable<ClipItem> items, ClipFilter filter, Action refresh,
        CancellationToken ct)
    {
        bool resolution = ClipQuery.MayMatchResolution(filter.Query);
        bool duration = filter.Duration != ClipDurationFilter.All;
        int changed = 0;
        long lastUpdate = Environment.TickCount64;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (!(resolution && item.Resolution is null) &&
                !(duration && item.Duration is null && !item.IsGif && !item.IsScreenshot)) continue;
            var meta = await ClipThumbnails.ReadMetadataAsync(item, ct);
            ct.ThrowIfCancellationRequested();
            if (meta.Duration is null && meta.Resolution is null) continue;
            item.Duration ??= meta.Duration;
            item.Resolution ??= meta.Resolution;
            if (++changed < 16 && Environment.TickCount64 - lastUpdate < 250) continue;
            refresh();
            changed = 0;
            lastUpdate = Environment.TickCount64;
        }
        if (changed > 0) refresh();
    }

    internal static bool IsInside(string path, string root)
    {
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
            return full.Equals(parent, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Разбить упорядоченный список на группы по дате записи.</summary>
    public static List<ClipGroup> GroupByDate(List<ClipItem> items)
    {
        var groups = new List<ClipGroup>();
        string? currentTitle = null;
        List<ClipItem>? current = null;

        foreach (var item in items)
        {
            string title = ClipGrouping.DateTitle(item.Created, DateTime.Today);
            if (title != currentTitle)
            {
                current = [];
                currentTitle = title;
                groups.Add(new ClipGroup(title, current));
            }
            current!.Add(item);
        }
        return groups;
    }

}
