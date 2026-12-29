using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aura.Core.Logging;

namespace Aura.Core.Settings;

public readonly record struct SettingsWriteResult(bool Saved, bool Applied)
{
    public bool Succeeded => Saved && Applied;
}

/// <summary>
/// Загрузка/сохранение настроек. Атомарная запись (tmp + Replace),
/// событие Changed для реактивного применения (перезапуск буфера, пересчёт статистики и т.п.).
///
/// Три правила, из-за которых здесь лок и своё имя временного файла:
///
/// 1. САМА ЗАПИСЬ ПОД ЛОКОМ. Save зовут и из потока интерфейса, и из фонового
///    потока сохранения клипа (счётчик повторов). Раньше оба писали в один и тот же
///    settings.json.tmp без всякой синхронизации: в лучшем случае это исключение,
///    которое проглатывалось логом, в худшем — потерянная запись.
///
/// 2. ВРЕМЕННЫЙ ФАЙЛ СВОЙ НА ПРОЦЕСС. Лок спасает только внутри процесса, а копия
///    с ключом --dev работает рядом с обычной и делит ту же папку настроек.
///
/// 3. СБРОС НА ДИСК ЯВНЫЙ. File.WriteAllText отдаёт данные кэшу файловой системы и
///    возвращается; после внезапной перезагрузки на месте настроек оказывался файл
///    нулевой длины. FlushFileBuffers до подмены это закрывает.
/// </summary>
public sealed class SettingsManager : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Папка настроек. Ключ --data-dir или переменная AURA_DATA_DIR подменяют её для
    /// проверочных прогонов: они не должны переписывать настройки установленной копии.
    /// Ключ нужен, потому что Aura запускается с правами администратора, а
    /// повышенный процесс получает окружение заново и переменную не видит.
    /// </summary>
    public static string Dir { get; } = ResolveDir();

    private static string ResolveDir()
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "--data-dir");
        if (i >= 0 && i + 1 < args.Length && args[i + 1].Length > 0) return args[i + 1];
        return Environment.GetEnvironmentVariable("AURA_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura");
    }
    private readonly string _directory;
    private readonly string _fallbackDirectory;
    private readonly bool _isolated;
    internal bool Isolated => _isolated;
    private readonly string _temporaryName = $"settings.json.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

    public SettingsManager() : this(Dir, Environment.GetCommandLineArgs().Contains("--data-dir") ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AURA_DATA_DIR"))) { }

    internal SettingsManager(string directory, bool isolated = true, string? defaultRecordings = null)
    {
        _directory = Path.GetFullPath(directory);
        _isolated = isolated;
        _fallbackDirectory = defaultRecordings ?? (isolated ? Path.Combine(_directory, "out") : new AppSettings().SaveRootPath);
    }

    private string FilePath => Path.Combine(_directory, "settings.json");
    /// <summary>Прошлая удачно записанная версия: File.Replace кладёт её сюда при каждом сохранении.</summary>
    private string BackupPath => Path.Combine(_directory, "settings.json.bak");
    private string TempPath => Path.Combine(_directory, _temporaryName);

    /// <summary>Защищает файл настроек и подмену объекта Current.</summary>
    private readonly object _sync = new();
    private readonly SemaphoreSlim _applyQueue = new(1, 1);
    private System.Threading.Timer? _retryStorage;
    private bool _disposed;
    private bool _readFailed;
    private bool? _startupChoiceAfterFailure;
    private bool _preserveBackup;
    private readonly Dictionary<string, string> _applyErrors = [];

    public AppSettings Current { get; private set; } = new();
    public bool AudioNeedsReview => Current.AudioNeedsReview;
    public bool ReadFailed => _readFailed;
    // Нельзя удалять действующую задачу Windows из-за временной ошибки чтения.
    // Явное изменение переключателя доступно и в этом состоянии.
    internal bool? WindowsStartupPreference
    {
        get
        {
            lock (_sync)
                return _isolated ? null : _readFailed ? _startupChoiceAfterFailure : Current.AutoStartWithWindows;
        }
    }
    public string? LastWriteError { get; private set; }
    public string? LastApplyError { get { lock (_sync) return _applyErrors.Values.FirstOrDefault(); } }
    public string? RecordingFolderError { get; private set; }
    public bool SavePending { get { lock (_sync) return _savePending; } }

    /// <summary>Сканирование запасной или уже заменённой папки не описывает постоянную библиотеку.</summary>
    internal bool CanPruneThumbnails(string recordings, string screenshots)
    {
        lock (_sync)
            return !_disposed && !_readFailed && RecordingFolderError is null &&
                Current.TemporarySaveRoot is null &&
                StringComparer.OrdinalIgnoreCase.Equals(Current.ConfiguredSaveRootPath, recordings) &&
                StringComparer.OrdinalIgnoreCase.Equals(Current.ScreenshotFolder, screenshots);
    }
    public event Action? PersistenceChanged;
    public event Action? RecordingFolderRestored;

    /// <summary>Срабатывает после Save(). Аргумент — имя изменённой группы ("" = неизвестно/всё).</summary>
    public event Action<string>? Changed;

    public void Load() => Load(restrictOutputToProfile: false);

    internal void Load(bool restrictOutputToProfile)
    {
        lock (_sync)
        {
            _savePending = false;
            _preserveBackup = false;
            _applyErrors.Clear();
            LastWriteError = null;
            _startupChoiceAfterFailure = null;
            try
            {
                _readFailed = false;
                Directory.CreateDirectory(_directory);
                Current = ReadOrRecover();
                // Старый профиль с противоречивыми настройками давал беззвучное
                // видео. Не подключаем ранее исключённый источник без согласия.
                if (Current.Audio.Conflict)
                {
                    Current.AudioNeedsReview = true;
                    Current.CaptureGameAudio = Current.CaptureMicrophone = false;
                    Log.Warn("Settings", "Режим звука не соответствует источникам. Нужен выбор на странице звука.");
                }
                else if (Current.CaptureGameAudio || Current.CaptureMicrophone) Current.AudioNeedsReview = false;
                Current.Normalize();
                // Для --dev --data-dir проверяем обе границы до создания каталогов,
                // пробной записи и постановки таймера восстановления. Data2 не входит в Data.
                if (restrictOutputToProfile &&
                    (!Storage.ClipIndex.ContainsPath(_directory, Current.ConfiguredSaveRootPath) ||
                     !Storage.ClipIndex.ContainsPath(_directory, Current.ScreenshotFolder)))
                {
                    Current.SaveRootPath = Current.ScreenshotFolder = _fallbackDirectory;
                    Current.AutoStartReplayBuffer = false;
                    Log.Info("App", $"Отладочная копия: записи только в {_fallbackDirectory}");
                }
                else if (_isolated)
                {
                    var standard = new AppSettings();
                    if (Current.ConfiguredSaveRootPath == standard.ConfiguredSaveRootPath)
                        Current.SaveRootPath = _fallbackDirectory;
                    if (Current.ScreenshotFolder == standard.ScreenshotFolder)
                        Current.ScreenshotFolder = _fallbackDirectory;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Settings", $"Не удалось прочитать настройки: {ex.Message}. Автозахват и звук отключены.");
                _readFailed = true;
                LastWriteError = ex.Message;
                Current = Defaults();
                Current.AutoStartReplayBuffer = false;
                Current.CaptureGameAudio = Current.CaptureMicrophone = false;
            }
            CheckRecordingFolderLocked();
        }
        NotifyStatus(PersistenceChanged);
    }

    private AppSettings Defaults()
    {
        var defaults = new AppSettings { SaveRootPath = _fallbackDirectory };
        if (_isolated)
        {
            defaults.ScreenshotFolder = _fallbackDirectory;
            defaults.AutoStartReplayBuffer = false;
        }
        return defaults;
    }

    private void CheckRecordingFolderLocked()
    {
        _retryStorage?.Dispose();
        _retryStorage = null;
        Current.TemporarySaveRoot = null;
        RecordingFolderError = null;
        string preferred = Current.ConfiguredSaveRootPath;
        try { CheckWritableDirectory(preferred); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            RecordingFolderError = ex.Message;
            Log.Warn("Settings", $"Папка записей недоступна ({preferred}): {ex.Message}");
        }
        if (!preferred.Equals(_fallbackDirectory, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                CheckWritableDirectory(_fallbackDirectory);
                Current.TemporarySaveRoot = _fallbackDirectory;
                Log.Warn("Settings", $"Временная папка записей: {_fallbackDirectory}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Error("Settings", $"Запасная папка записей недоступна: {ex.Message}");
            }
        }
        _retryStorage = new System.Threading.Timer(_ => RetryRecordingFolder(), null, 30_000, Timeout.Infinite);
    }

    internal static void CheckWritableDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        // CreateDirectory не проверяет право записи в уже существующую папку.
        string probe = Path.Combine(directory, $".aura-{Guid.NewGuid():N}.tmp");
        using var output = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.DeleteOnClose);
    }

    internal bool RetryRecordingFolder()
    {
        AppSettings current;
        string preferred;
        lock (_sync)
        {
            if (_disposed || RecordingFolderError is null) return false;
            current = Current;
            preferred = current.ConfiguredSaveRootPath;
        }
        // Проверка отключённого диска не должна задерживать изменения настроек.
        try { CheckWritableDirectory(preferred); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            lock (_sync)
                if (!_disposed && ReferenceEquals(current, Current) && Current.ConfiguredSaveRootPath == preferred)
                    _retryStorage?.Change(30_000, Timeout.Infinite);
            return false;
        }
        lock (_sync)
        {
            if (_disposed || !ReferenceEquals(current, Current) || Current.ConfiguredSaveRootPath != preferred ||
                RecordingFolderError is null) return false;
            ClearStorageRetryLocked();
        }
        bool applied = NotifyChanged("storage");
        if (applied) NotifyStatus(RecordingFolderRestored);
        return applied;
    }

    private void ClearStorageRetryLocked()
    {
        Current.TemporarySaveRoot = null;
        RecordingFolderError = null;
        _retryStorage?.Dispose();
        _retryStorage = null;
    }

    /// <summary>
    /// Прочитать settings.json. Если он испорчен (обрыв питания посреди записи,
    /// ручная правка с ошибкой), файл не пропадает: он откладывается рядом как
    /// «settings.json.broken-…», а настройки берутся из прошлой удачной версии.
    /// Раньше испорченный файл молча заменялся значениями по умолчанию при первом
    /// же сохранении, и все настройки терялись насовсем.
    /// </summary>
    private AppSettings ReadOrRecover()
    {
        try
        {
            return Deserialize(ReadText(FilePath));
        }
        catch (FileNotFoundException)
        {
            try { return Deserialize(ReadText(BackupPath)); }
            catch (FileNotFoundException) { return Defaults(); }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            string broken = Path.Combine(_directory, $"settings.json.broken-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
            try { File.Copy(FilePath, broken, overwrite: false); }
            catch (Exception copy) { Log.Warn("Settings", $"Не удалось отложить повреждённый профиль: {copy.Message}"); }
            Log.Error("Settings", $"settings.json испорчен ({ex.Message}), копия: {Path.GetFileName(broken)}");
            _preserveBackup = true;
            AppSettings backup;
            try { backup = Deserialize(ReadText(BackupPath)); }
            catch (Exception bex) when (bex is JsonException or NotSupportedException or ArgumentException or FileNotFoundException)
            {
                throw new InvalidDataException("Профиль повреждён. Резервной копии нет или её не удалось прочитать.",
                    new AggregateException(ex, bex));
            }
            // Ошибка доступа к .bak должна блокировать запись, как и для основного файла.
            // Повреждённый профиль ни при каких повторах не подменяет исправную копию.
            try
            {
                File.Copy(BackupPath, TempPath);
                File.Replace(TempPath, FilePath, destinationBackupFileName: null);
                _preserveBackup = false;
                Log.Warn("Settings", "Настройки восстановлены из settings.json.bak");
            }
            catch (Exception copyEx) when (copyEx is IOException or UnauthorizedAccessException)
            {
                _savePending = true;
                LastWriteError = copyEx.Message;
                Log.Warn("Settings", $"Не удалось восстановить settings.json из резервной копии: {copyEx.Message}");
                try { File.Delete(TempPath); }
                catch (Exception cleanup) { Log.Warn("Settings", $"Не удалось убрать {TempPath}: {cleanup.Message}"); }
            }
            return backup;
        }
    }

    private static string ReadText(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException ex) when (attempt < 2 && (ex.HResult & 0xffff) is 32 or 33) { Thread.Sleep(100); }
        }
    }

    internal static AppSettings Deserialize(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("Ожидался объект настроек.");
        // Future enum names or out-of-range numeric values keep this version's field default, preserving other settings.
        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!property.PropertyType.IsEnum || node[property.Name] is not JsonValue value) continue;
            if (value.TryGetValue<string>(out var text))
            {
                if (!Enum.TryParse(property.PropertyType, text, true, out var parsed) ||
                    !Enum.IsDefined(property.PropertyType, parsed!))
                    node.Remove(property.Name);
            }
            else if (value.TryGetValue<int>(out int num))
            {
                object enumVal = Enum.ToObject(property.PropertyType, num);
                if (!Enum.IsDefined(property.PropertyType, enumVal))
                    node.Remove(property.Name);
            }
        }
        return node.Deserialize<AppSettings>(JsonOpts) ?? throw new JsonException("файл пуст");
    }

    internal bool NotifyChanged(string group)
    {
        string? failure = null;
        if (Changed is { } handlers)
            foreach (Action<string> handler in handlers.GetInvocationList())
                try { handler(group); }
                catch (Exception ex)
                {
                    failure ??= ex.GetBaseException().Message;
                    Log.Error("Settings", $"Применение настроек ({group}): {ex}");
                }
        bool report;
        lock (_sync)
        {
            if (group == "storage") failure ??= RecordingFolderError;
            report = failure is not null || _applyErrors.ContainsKey(group) || group == "" && _applyErrors.Count != 0;
            if (failure is not null) _applyErrors[group] = failure;
            else if (group == "") _applyErrors.Clear();
            else _applyErrors.Remove(group);
        }
        if (report) NotifyStatus(PersistenceChanged);
        return failure is null;
    }

    private static void NotifyStatus(Action? subscribers)
    {
        if (subscribers is null) return;
        foreach (Action handler in subscribers.GetInvocationList())
            try { handler(); }
            catch (Exception ex) { Log.Error("Settings", $"Уведомление о состоянии: {ex}"); }
    }

    public SettingsWriteResult Reset()
    {
        bool saved;
        lock (_sync)
        {
            _readFailed = false;
            _startupChoiceAfterFailure = null;
            Current = Defaults();
            CheckRecordingFolderLocked();
            saved = SaveLocked();
        }
        NotifyStatus(PersistenceChanged);
        return new(saved, NotifyChanged(""));
    }

    /// <summary>Изменения в памяти и их запись на диск имеют раздельный результат.</summary>
    public SettingsWriteResult Update(Action<AppSettings> change, string changedGroup = "")
    {
        bool saved, report;
        lock (_sync)
        {
            string previous = Current.ConfiguredSaveRootPath;
            bool temporary = Current.TemporarySaveRoot is not null;
            bool startup = Current.AutoStartWithWindows;
            var audio = Current.Audio;
            change(Current);
            if (_readFailed && Current.AutoStartWithWindows != startup)
                _startupChoiceAfterFailure = Current.AutoStartWithWindows;
            if (changedGroup == "audio" || Current.Audio != audio) Current.AudioNeedsReview = false;
            report = LastWriteError is not null;
            saved = SaveLocked();
            if (previous != Current.ConfiguredSaveRootPath ||
                temporary && Current.TemporarySaveRoot is null ||
                changedGroup == "storage" && RecordingFolderError is not null)
                CheckRecordingFolderLocked();
        }
        if (!saved || report) NotifyStatus(PersistenceChanged);
        return new(saved, NotifyChanged(changedGroup));
    }

    /// <summary>Одна правка всех страниц, один сброс на диск и одно применение в движке.</summary>
    public Task<SettingsWriteResult> ApplyAsync(Action<AppSettings> change, string group) =>
        SerializeAsync(() => Update(change, group));

    internal Task<SettingsWriteResult> RetryFailedAsync() => SerializeAsync(() =>
    {
        bool saved = FlushDeferred();
        if (_readFailed) return new(false, false);
        string[] groups;
        lock (_sync) groups = _applyErrors.Keys.ToArray();
        bool applied = true;
        foreach (string group in groups)
            applied &= group == "storage" && RecordingFolderError is not null
                ? RetryRecordingFolder()
                : NotifyChanged(group);
        return new(saved, applied);
    });

    private async Task<SettingsWriteResult> SerializeAsync(Func<SettingsWriteResult> apply)
    {
        await _applyQueue.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(apply).ConfigureAwait(false); }
        finally { _applyQueue.Release(); }
    }

    /// <summary>Для ползунков изменения действуют сразу, а запись объединяется за 400 мс.</summary>
    public void UpdateDeferred(Action<AppSettings> change, string changedGroup = "")
    {
        lock (_sync)
        {
            change(Current);
            _deferredSave ??= new System.Threading.Timer(_ => FlushDeferred(), null, Timeout.Infinite, Timeout.Infinite);
            _deferredSave.Change(400, Timeout.Infinite);
            _savePending = true;
        }
        NotifyChanged(changedGroup);
    }

    private System.Threading.Timer? _deferredSave;
    private bool _savePending;

    public bool FlushDeferred()
    {
        bool saved, report;
        lock (_sync)
        {
            if (!_savePending) return LastWriteError is null;
            report = LastWriteError is not null;
            saved = SaveLocked();
        }
        if (!saved || report) NotifyStatus(PersistenceChanged);
        return saved;
    }

    public SettingsWriteResult Save(string changedGroup = "") => Update(_ => { }, changedGroup);

    private bool SaveLocked()
    {
        _savePending = true;
        if (_readFailed)
        {
            Log.Warn("Settings", "Сохранение пропущено: файл настроек не удалось прочитать. Повторите загрузку или выполните явный сброс.");
            return false;
        }
        string tmp = TempPath;
        try
        {
            Current.Normalize();
            Directory.CreateDirectory(_directory);
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, Current, JsonOpts);
                file.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, _preserveBackup ? null : BackupPath, ignoreMetadataErrors: true);
            else File.Move(tmp, FilePath);
            _preserveBackup = false;
            LastWriteError = null;
            _savePending = false;
            return true;
        }
        catch (Exception ex)
        {
            LastWriteError = ex.Message;
            Log.Error("Settings", $"Не удалось сохранить настройки: {ex.Message}");
            try { File.Delete(tmp); }
            catch (Exception cleanup) { Log.Warn("Settings", $"Не удалось убрать {tmp}: {cleanup.Message}"); }
            return false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _deferredSave?.Dispose();
            _retryStorage?.Dispose();
        }
        FlushDeferred();
    }
}
